<p align="center"><img src="assets/icon.svg" width="160" height="160" alt="Unbound"></p>

# Unbound

Unbound runs Unity projects straight from their sources without the Unity Editor. It reads the
scenes, prefabs, `.meta` files, assets and C# scripts, then compiles and plays the game in its own
engine. You don't need to build a player first. It is an iteration tool: start the game, edit code
or content, and see the change in the running game.

```sh
unbound run -p ~/projects/my-game
```

Under the hood, Unbound is a clean-room implementation of the Unity runtime and API in Rust and
C# (.NET / CoreCLR). No Unity source code, Unity Editor binaries, or pre-generated Unity API stubs
are kept in the repository: compatibility stubs for unimplemented API surface are generated locally
at build time from the target Unity release's reference assemblies, and every engine subsystem is
implemented from scratch against Unity's public documentation and Editor-referenced probe projects
(`tests/projects/`).

Windowing and input use [winit](https://github.com/rust-windowing/winit), rendering runs directly
on [wgpu](https://wgpu.rs) (Vulkan, OpenGL Core, and Metal) with native Rust scene/culling/skinning/particle
systems, audio runs in Unbound's own native mixer, 3D physics comes from PhysX 4.1 (the version
Unity uses), cloth from NvCloth, and 2D physics from a C# port of Box2D. Shaders are compiled from
Unity's own shader sources rather than hand-ported. See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
for the design.

> **Status: active development.** Unbound targets **Unity 6 (6000.0.x)** projects on Linux (OpenGL
> Core and Vulkan) and macOS (Apple Silicon Metal). Core objects and the player loop, scenes and
> prefabs, serialization, uGUI, TextMeshPro, IMGUI, UI Toolkit, 2D and 3D physics, animation,
> particles, navigation, terrain, audio and video, the built-in render pipeline, URP 17 (including
> 2D, Shader Graph, Adaptive Probe Volumes, BatchRendererGroup and VFX Graph), and Play-mode Editor
> APIs already run real games. Some APIs are still stubbed (mostly interactive Editor tooling), and
> some content (such as HDRP and legacy `.dae`/`.3ds`/`.max` models) isn't supported yet.
> `unbound doctor` and `unbound api-gaps` show what your project uses that Unbound lacks.
> [docs/COMPATIBILITY_GAPS.md](docs/COMPATIBILITY_GAPS.md) lists the known gaps.

## Feature parity

Each feature is checked against the Unity 6000.0.71f1 Editor by 753 Editor-referenced probe
projects in `tests/projects/` (757 probe suites total, plus macOS Apple Silicon Metal references
and 10,260+ managed unit tests).

Legend:
- **[x]** — **Parity**: matches the Unity 6000.0.71f1 Editor reference across measured probes.
- **[x] ◌** — **Implemented (minor edge-case or numeric differences)**: feature works end-to-end in
  real projects and passes measured probes, with small numeric/encoder residuals or uncommon
  settings documented in [docs/COMPATIBILITY_GAPS.md](docs/COMPATIBILITY_GAPS.md).
- **[ ] 🚧** — **Partial / in progress**: specific sub-features are not finished yet.
- **[ ]** — **Not started / unsupported**: not implemented yet (or fails loudly via `unbound doctor`).

The open details are in [docs/COMPATIBILITY_GAPS.md](docs/COMPATIBILITY_GAPS.md) and the work order
in [docs/ROADMAP.md](docs/ROADMAP.md).

- [x] ◌ **Pipeline**
  - [x] Script assembly graph and compilation (188 package assemblies match the Editor's)
  - [x] IL post-processors (`*.CodeGen`) in Edit/Play mode
  - [x] Registry packages without `Library/PackageCache`
  - [x] No Unity installation needed (release files from Unity's downloads)
  - [x] Hot reload, source generators, ScriptedImporters (with disk artifact caching)
  - [x] Build-time compatibility stub generation (`Unbound.ApiTools`, cached by content hash;
    `unbound api-check`: 0 errors in 4,167 hand-written types with 101 exact release exceptions;
    default state: 18,519 exact rows match the Editor, 171 queued/different)
  - [ ] 🚧 Remaining Editor API stubs: across 11 Unity 6 test projects, 98.2–99.7% of API uses
    reach implemented members; 1,521 distinct referenced members remain stubs or absent (1,519
    stubs, 2 absent — 1,422 of them `UnityEditor` API; scan of 2026-12-07)
- [x] **Core runtime**
  - [x] Objects, components, player loop and messages
  - [x] Native Rust SoA `Transform` hierarchy and `RenderWorld` frustum/layer/LOD/shadow culling
  - [x] Scenes, prefabs and Unity serialization
  - [x] Jobs, Collections, Burst (runs managed)
  - [x] Profiling API and `Unity.Properties`
  - [x] Playables and Timeline (generic and humanoid animation, playable root motion, experimental
    texture playables and drawing)
  - [x] `LazyLoadReference`, batch `SetGameObjectsActive`/`InstantiateGameObjects`,
    `YieldInstruction` marshalling, `SessionState` across `RequestScriptReload`
  - [x] Platform and `SystemInfo` parity (Linux desktop, macOS Apple Silicon, and Android/iOS Editor
    answers)
- [x] ◌ **Input**
  - [x] Legacy Input Manager (programmatic default axis table, zero verbatim asset templates)
  - [x] Input System: keyboard, mouse, `Mouse.WarpCursorPosition` (Linux X11 and macOS),
    PlayerInput, uGUI module
  - [x] Gamepads through SDL (upstream `SDL_GameControllerDB`), unmapped Linux SDL joysticks, and
    dual-motor rumble
  - [x] IME (Linux X11 and macOS) and Pen (legacy Linux/macOS, macOS Input System)
  - [ ] 🚧 Wayland IME/warp/clipboard and Linux Input System Pen
- [x] ◌ **Rendering: built-in pipeline**
  - [x] Forward, Deferred and Vertex Lit lighting: pixel, vertex and SH lights, cookies, shadows
    (OpenGL Core, Vulkan, Metal), scale-free rigid light transforms
  - [x] CommandBuffer, `Graphics.Draw*`, `RenderMeshPrimitives`, `RenderPrimitivesIndirect`,
    `SetInstanceMultiplier`, `GraphicsFence`, `GL`, RenderTexture (incl. depth-only ops), compute,
    `wrapModeW`
  - [x] Auto GPU instancing and static batching
  - [x] Geometry and tessellation shaders and conservative rasterization (Linux OpenGL Core and
    Vulkan)
  - [x] Camera depth, normal and motion-vector textures; `FrameTimingManager` (Vulkan and Metal GPU
    timestamps)
  - [x] LODGroup (no cross-fades), Projectors, replacement shaders, reflection probes, halos, flares
  - [x] Baked lighting: lightmaps, light probes (incl. per-scene and `LightProbesQuery`), skybox
    ambient, Shadowmask mixing
  - [x] Texture mipmap limit, `TextureMipmapLimitGroups`, and mipmap streaming API/budgets
  - [x] ◌ Baking in Unbound (Progressive Lightmapper): atlas layout (incl. `Limit Lightmap Count`),
    filters, denoising, ambient occlusion, soft and area lights, cookies, directional maps, live
    `Lightmapping.lightingDataAsset` reload (minor numeric differences and a few uncommon settings
    refused with a notice)
  - [x] ◌ Precomputed realtime GI (Enlighten): runtime update, directionality, light probes,
    environment, automatic charts, from-scratch precompute with `LightingData.asset` writing, URP
    and gamma support (minor edge cases documented in [docs/REALTIME_GI.md](docs/REALTIME_GI.md))
- [x] ◌ **Rendering: scriptable pipelines**
  - [x] SRP core: contexts, culling, renderer lists, render passes, SRP Batcher, auto GPU
    instancing and static batching
  - [x] URP 17 Forward, Forward+ and Deferred, shadows, post-processing, camera stacking
  - [x] URP 2D renderer: 2D lights, shadows, and normal-mapped deformed `SpriteSkin` lighting
  - [x] Shader Graph
  - [x] Adaptive Probe Volumes: bake and lighting (L1/L2 SH, sky occlusion, rendering layers,
    lighting scenarios, streaming; Linux OpenGL Core and macOS Metal)
  - [x] ◌ BatchRendererGroup / GPU Resident Drawer (Linux OpenGL Core/Vulkan and macOS Metal,
    incl. `LODCrossFadeKeyword` and `BatchFilterSettings` filtering; a few unmeasured cases such as
    material filters remain)
  - [x] ◌ VFX Graph: simulation, quad, mesh, strip, point, line, cube and URP decal outputs,
    motion vectors, lit outputs with Light Probes and APV (Linux OpenGL Core and macOS Metal), graph
    files saved as the Editor saves them; a few unmeasured cases left
  - [ ] HDRP
- [x] ◌ **Textures and shaders**
  - [x] Shaders compiled from Unity's own sources (SubShader tag/SRP/device selection,
    `Shader.renderQueue`, `#pragma instancing_options`, geometry and tessellation stages, persistent
    Vulkan and Metal pipeline caches)
  - [x] Texture2D, RenderTexture and bundle mip chains; `Alpha8` single-channel GPU storage;
    `R8`/`RG16` sRGB views; 16-bit packed Metal targets and signed format readback
  - [x] DDS, KTX and ASTC source files (`IHVImageFormatImporter`)
  - [x] Lightmap UV generation (`generateSecondaryUV`)
  - [x] ◌ Block-compressed imports (BC, ETC, ASTC, Crunch) with minor per-profile encoder residuals
- [x] **Physics**
  - [x] 3D physics on PhysX 4.1.2: bodies, shapes, queries, events, joints, joint projection,
    `Physics.BakeMesh`
  - [x] `ArticulationBody` (tree, joints, drives, dynamics, mass properties, batch and inverse
    dynamics, layers/CCD, nonconvex shapes, live topology edits; >64-link hierarchies open)
  - [x] CharacterController, WheelCollider, Cloth on NvCloth
  - [x] 2D physics (Box2D): contacts, contact features, collider skin, and 2D force send/receive
    layers
- [x] **Animation**
  - [x] Legacy Animation and Animator (generic and humanoid, root motion, `SyncLayer`, playable
    parameter binding)
  - [x] Playable root motion (generic and humanoid, `AnimationStream` velocity and motion)
  - [x] Native SIMD `SkinnedMeshRenderer` skinning and blend shapes (incl. GPU buffers)
  - [x] Animation Rigging, Constraints (incl. animated `m_Weight`/`m_Active`), Cinemachine track
- [x] ◌ **Particles and effects**
  - [x] Particle System modules: main, shapes, velocity/force/limit/drag, color/size/rotation,
    custom data, Noise, Trails (incl. ribbons, `GetTrails`/`SetTrails`, `BakeMesh`/`BakeTrailsMesh`),
    Lights, Sub-emitters, Triggers, and 2D/3D World collisions (incl. `TilemapCollider2D` and 3D
    voxel-cache scheduling)
  - [x] Native Rust particle mesh builder, Particle System jobs (`IJobParticleSystem*`,
    `OnParticleUpdateJobScheduled`), and wind zones on particles
  - [x] ◌ `ParticleSystemForceField` (shapes, rotation, scene/prefab deserialization and Box
    `Texture3D` vector fields implemented; imported vector field assets and non-Box vector-field
    shapes/curves still open)
- [x] ◌ **Navigation**
  - [x] NavMesh data, queries and runtime builds
  - [x] NavMeshAgent, local avoidance, NavMeshObstacle shapes/carving, and off-mesh links
  - [ ] 🚧 Runtime NavMesh height-mesh generation and stacked multi-layer wide links
- [x] **Terrain and trees**
  - [x] TerrainData (incl. `heightmapTexture`/`holesTexture`/`normalmapTexture`), TerrainCollider,
    terrain shaders, heightmap LOD, auto-connect, `TerrainCallbacks`
  - [x] Instanced and URP terrains, details and grass quads (incl. neighbor-respecting normals),
    tree billboards
  - [x] SpeedTree 7 (`.spm`), 8 (`.st`) and 9 (`.st9`) import and wind (incl. Nature tree wind)
- [x] **UI and text**
  - [x] uGUI (incl. `GraphicRaycaster` canvas ordering)
  - [x] TextMeshPro, TextCore (incl. colour bitmap glyphs), legacy TextMesh
  - [x] IMGUI
  - [x] UI Toolkit runtime: UXML, USS (incl. property validation, transitions and `text-shadow`),
    layout, events, `Painter2D`, `VectorImage`/SVG, controls (incl. `EnumField`, `MinMaxSlider`,
    `ContextualMenuManipulator`, `<Columns>`, `TreeView`, `MultiColumn*`, `TabView`, data binding)
- [x] **Audio and video**
  - [x] AudioSource, mixers, effects, 3D sound, surround output, `AudioRandomContainer`, streamed
    `AudioClip` completion
  - [x] Tracker modules (`.mod`, `.xm`, `.s3m`, `.it`)
  - [x] `Microphone` recording on Linux PulseAudio and macOS CoreAudio
  - [x] Spatializer, ambisonic and native AudioMixer DSP plugins (Linux and macOS)
  - [x] VideoPlayer (through the system's ffmpeg): built-in RP and URP camera planes, audio output
    (`AudioSource`, `Direct`, `APIOnly`), HTTP URL sources, and VP8 alpha
- [x] ◌ **Assets**
  - [x] Model (`.fbx`, `.obj`, `.blend` via Blender), texture, audio and font import
  - [x] AssetBundles (UnityFS), Addressables in Play mode
  - [x] Sprite atlases (V1 and V2, lazy page loading, secondary pages, Editor extensions), YAML
    Sprite v2, Tilemap, SpriteShape, 2D Animation
  - [x] First-run import pass, session re-imports, importer overrides, `Refresh` and
    `ImportAsset(ForceUpdate)` in-place updates, `AssetPostprocessor` callbacks, and `.meta` parity
  - [x] ◌ Scene and prefab saves (scene/material/ScriptableObject saves, prefab overrides,
    structural prefab saves, `SaveAsPrefabAssetAndConnect`, and dependent reload implemented; a few
    rare component writers, variant-base applies, and non-default `ConvertToPrefabInstance` modes
    remain open)
  - [ ] `.dae`, `.3ds`, `.dxf`, `.max`, `.ma`, `.mb` models (fail loudly and listed by
    `unbound doctor`)
- [x] ◌ **Networking and services**
  - [x] UnityWebRequest (incl. progressive download handlers and AssetBundle caching), Localization,
    XR without a device
  - [x] Unity Transport TLS and DTLS end-to-end (`Unity.TLS.LowLevel.Binding` on Mbed TLS and
    `com.unity.transport` TLS/DTLS)
  - [x] ◌ Netcode for GameObjects and Multiplayer Play Mode virtual players (host/client and
    virtual project clone launches work on Linux and macOS; no Editor reference yet for MPPM)
- [x] ◌ **Editor API in Play mode**
  - [x] Undo, Selection, EditorSceneManager, compilation queries, `ShaderUtil`, `SerializedProperty`
    `.Array`, offline `PackageManager.Client.SearchAll`, offline `EditorServices` (consent, crash
    metadata, analytics)
  - [x] Clean-room Editor UI API: IMGUI editors and fields, property drawers, TreeView,
    ReorderableList, and UI Toolkit `InspectorElement` / `BindingExtensions`
  - [x] ProjectSettings assets as the Editor's objects, saved as it saves them
  - [x] Test Framework (`unbound test`)
  - [x] Project files (`.meta`, package lock, build settings, VFX graphs, and core scene/prefab
    saves) written as the Editor writes them
  - [x] Enter Play Mode options (no domain or scene reload), `RequestScriptReload` (with
    `SessionState` persistence), and measured built-in `ExecuteMenuItem` commands
  - [ ] 🚧 Interactive Editor windows and unmeasured built-in menus

## Install

Linux x86_64 and macOS (Apple Silicon):

```sh
curl -fsSL https://raw.githubusercontent.com/ShayperCool/unbound/main/install.sh | sh
```

This installs into `~/.unbound` and links `~/.local/bin/unbound`. To pick a release, set
`UNBOUND_VERSION=v6.0.2`. You can also download an archive from
[Releases](https://github.com/ShayperCool/unbound/releases) and unpack it anywhere. The `unbound`
binary in its `bin/` works from any location.

### Requirements

- **.NET 10** runtime or SDK. Unbound looks in `DOTNET_ROOT`, `~/.dotnet` and the system
  locations. If you don't have it:
  `curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0 --runtime dotnet`
- **A GPU with OpenGL Core or Vulkan** (Linux) or **Metal** (macOS).
- Linux: Wayland or X11 for a window (`--headless` needs neither). SDL2 is optional (needed for
  gamepads), and libopus is optional (needed for `--remote` sound).
- **Unity's own files** (reference assemblies, built-in resources, built-in packages and shader
  sources) for the project's release. Unbound only reads these files and never runs the Editor. It
  takes them from a Unity Hub installation of that release, or `--unity <path>` /
  `UNBOUND_UNITY`. If neither is available, it downloads the release's Editor archive from
  Unity once (several GB) into `~/.cache/unbound/editors/`. Your use of these files is subject to
  Unity's terms.

On macOS, a release archive downloaded with a browser is quarantined by Gatekeeper. Run
`xattr -dr com.apple.quarantine <unpacked dir>` before the first start, or install with the script
above, which isn't affected.

## Use

```sh
unbound info    -p <project>              # release, profile, packages, assets
unbound run     -p <project>              # compile and play the first build scene, hot-reloading edits
unbound run     -p <project> --scene Assets/Scenes/Level1.unity --size 960x540
unbound run     -p <project> --headless 300 # run 300 frames without a window
unbound edit    -p <project> --mcp-http 127.0.0.1:7842 # interactive Edit mode + MCP server
unbound compile -p <project>              # compile the script assemblies only
unbound test    -p <project>              # run Unity Test Framework tests, NUnit XML results
unbound doctor  -p <project>              # content Unbound cannot read yet
unbound api-gaps -p <project>             # Unity API the project uses that Unbound lacks
```

`unbound run` behaves as the Editor's Play mode by default (`UNITY_EDITOR` defined). Add
`--player` to compile as a player. `unbound <command> --help` lists every option, including the
scripted input (`--tap`, `--type`, `--press`, ...) and the screenshots used for automated runs.

Unbound writes a project's files where the Unity Editor would: opening a project gives each new
file and folder its `.meta` and writes `Packages/packages-lock.json` when there is none, and what
editor scripts change through the AssetDatabase, importers and settings APIs is saved as the
Editor saves it. What Unbound makes for itself (caches, the view of the project the game runs
in, logs, test results) goes to `<project>/Library/Unbound/` and `~/.cache/unbound/`
(`$XDG_CACHE_HOME/unbound`); Unity's own files in `Library/` are never touched (a
`LibraryUnbound` left by an earlier version is removed when the project is opened, its logs,
test results and editor user settings moved over). `--project-data <dir>` or
`UNBOUND_PROJECT_DATA` puts that directory elsewhere: relative to the project, or absolute and
possibly outside it; not in `Assets/`, `Packages/`, `ProjectSettings/` or Unity's `Library/`
(other than `Library/Unbound`). In the project it also holds a `.gitignore` of its own, so it
stays out of the project's version control without a change to the project's files. PlayerPrefs
and `Application.persistentDataPath` are the Editor's own unless you pass `--player-prefs` or
`--persistent-data-path`.

## Interactive Edit Mode & MCP Setup

`unbound edit` opens a Unity project in **Interactive Edit Mode** with a Unity-style interactive
Scene View (RMB fly-look + WASD/QE, Alt+LMB orbit, MMB pan, scroll zoom, `F` frame, LMB raycast
picking with overlap cycling & multi-select, 3D Move/Rotate/Scale gizmos on `Q`/`W`/`E`/`R`/`X`,
and `Cmd/Ctrl+S`/`D`/`P`/`Z` + `Delete`/`Backspace` productivity shortcuts with grouped Undo) and
a built-in **Rust-hosted MCP server** (`crates/unbound-mcp`), letting you and AI agents share live
selection, inspect component/shader schemas, reason spatially with world bounds & scene raycasts,
author standard Unity `.anim` / `.controller` YAML animations, edit scenes/prefabs/assets/settings,
inspect live Play-mode telemetry (`runtime_stats`), render live or headless screenshots (including
`ScreenSpaceOverlay` UI), drive Play-mode input, recompile scripts with in-process domain reload,
and run EditMode/PlayMode tests—without dropping the MCP connection across Play transitions or
domain reloads.

### Launch `unbound edit`

```sh
# Live interactive window with an HTTP MCP endpoint for agents to attach to
unbound edit -p /path/to/project --mcp-http 127.0.0.1:7842

# Headless background session over stdio (with offscreen GPU rendering and PNG screenshots)
unbound edit -p /path/to/project --headless --mcp-stdio

# Both transports together (ephemeral HTTP port printed to stderr)
unbound edit -p /path/to/project --headless --mcp-stdio --mcp-http 127.0.0.1:0
```

### MCP client configuration (ready-to-copy)

For stdio MCP clients (Claude Desktop, Cursor, Codex, T3 Code, etc.):

```json
{
  "mcpServers": {
    "unbound-edit": {
      "command": "unbound",
      "args": [
        "edit",
        "-p",
        "/path/to/your-unity-project",
        "--headless",
        "--mcp-stdio"
      ]
    }
  }
}
```

Drop `--headless` to watch edits and Play mode in a live window while the agent works, or use
`--mcp-http 127.0.0.1:7842` and point Streamable HTTP MCP clients at `http://127.0.0.1:7842/mcp`.

### Capabilities

- **Session & Play mode**: `Edit <-> Play` transitions with automatic snapshot/restore of all open
  scenes (including unsaved edits and `isDirty` flags), pause/resume/step, Enter Play Mode options,
  and safe unsaved-changes guards on `session_close`.
- **Scenes & hierarchy**: create, open (`Single`/`Additive`), close, save, inspect full hierarchies
  with generation-checked handles, and search by name/path/tag/layer/component/prefab.
- **Objects, components, properties & Undo**: create/duplicate/delete/modify GameObjects and
  primitives, transforms, component add/remove/enable/reorder, universal `SerializedObject` /
  `SerializedProperty` editing (scalars, enums, vectors, colors, curves, gradients, arrays, nested
  structs, object/asset references), and grouped Undo/Redo.
- **Prefabs, assets & project settings**: prefab creation, instantiation, override inspection,
  apply/revert, unpacking, and direct prefab stage editing; asset CRUD, importer settings, and
  standard Unity YAML persistence for Build Settings, Tags, Layers, and PlayerSettings.
- **Introspection, spatial placement & animation authoring**: discover serialized component/script
  fields, enums, ranges, tooltips, and defaults (`type_inspect`), inspect shader & material
  properties (`shader_properties_list`), query combined world bounds (`bounds_get`) and raycast
  against scene meshes/colliders with surface normals (`scene_raycast`), author standard Unity
  `.anim` clips (`animation_clip_set_curve`/`get`) and `.controller` state machines
  (`animator_controller_create`/`inspect`/`edit`), and inspect live Play-mode telemetry
  (`runtime_stats`).
- **Batch execution, uGUI/Canvas, lighting & 2D/Tilemaps**: run multi-step MCP batches in one
  round-trip with grouped Undo and `$0.id`/`$prev.id` result interpolation (`batch_execute`),
  author uGUI hierarchies (`ui_create`) and anchor presets (`rect_transform_get`/`set`), configure
  scene lighting/fog/skybox/sun (`render_settings_get`/`set`), slice 2D sprite sheets
  (`sprite_slice_set`), and build Grid/Tilemap levels (`tilemap_create`, `tilemap_set_tiles`,
  `tilemap_get_tiles`) persisted in standard Unity YAML.
- **ParticleSystem VFX, physics matrices & packages/asmdef**: inspect, author, and Undo-track
  `ParticleSystem` modules and `ParticleSystemRenderer` (`particle_system_get`/`set`) with
  Edit-mode `Simulate` preview (`particle_system_preview`) and scene YAML persistence; configure
  3D/2D physics gravity, solver iterations, contact offsets, and Layer Collision Matrices
  (`physics_settings_get`/`set`) persisted to `DynamicsManager.asset` and `Physics2DSettings.asset`;
  and inspect UPM packages (`packages_list`) and create/list Unity `.asmdef` assemblies
  (`asmdef_list`, `asmdef_create`).
- **Project settings, audio authoring, prefab overrides & scene validation**: manage custom Tags,
  User Layers (`8..31`), Sorting Layers (`tags_layers_get`/`set`), Build Settings scenes
  (`build_settings_get`/`set`), Quality levels (`quality_settings_get`/`set`), and Player Settings
  (`player_settings_get`/`set`) in standard Unity `ProjectSettings/*.asset` YAML; configure
  `AudioSource` components (`audio_source_get`/`set`) with Undo/Redo and scene YAML persistence and
  edit `AudioImporter` `.meta` settings (`audio_import_get`/`set`); inspect, apply, revert, and
  unpack prefab overrides (`prefab_overrides_get`, `prefab_override_apply`, `prefab_override_revert`,
  `prefab_unpack`); and validate scenes/prefabs for missing scripts, broken asset references,
  duplicate `AudioListener`/`EventSystem`, missing build-settings scenes, and invalid colliders
  (`scene_validate`, `asset_dependencies`).
- **Viewport, screenshots, input & automation**: Edit-mode camera with world-space grid and gizmos,
  PNG screenshots (`editor_camera`, `game_view`, or specific scene cameras), Play-mode mouse/key/text
  input injection, frame/condition waiting, persistent console logs, live `scripts_compile` with
  in-process domain reload, `[MenuItem]` execution, static method invocation, and Unity Test
  Framework runs (`EditMode` and `PlayMode`).

See [docs/EDIT_MCP.md](docs/EDIT_MCP.md) for the complete CLI and MCP tool reference.

## Build from source

You need Rust (the toolchain in `rust-toolchain.toml`, installed by rustup), the .NET 10 SDK, a
C/C++ compiler, CMake and Python 3. On Linux you also need the Wayland/xkbcommon development
headers. Compatibility stubs for unimplemented Unity API surface are generated automatically at
build time from the target Unity release's reference assemblies (cached by content hash under
`target/managed-build/generated-stubs/`), so no generated API stubs are stored in Git.

```sh
cargo build --release --locked -p unbound   # also builds the managed engine into target/managed
target/release/unbound run -p <project>
```

On Windows (x86_64, MSVC) you need Visual Studio 2022 Build Tools with the "Desktop development
with C++" workload (MSVC and the Windows SDK), CMake, Ninja (for `shaderc-sys`), Python 3 (`python`
on `PATH`, or set `PYTHON`) and the .NET 10 SDK (found through `DOTNET_ROOT`, `%USERPROFILE%\.dotnet`,
`%ProgramFiles%\dotnet` or `PATH`). Then build from a normal PowerShell prompt:

```powershell
cargo build --release --locked -p unbound
target\release\unbound.exe run -p <project> --force-vulkan
```

On Windows Unbound answers as the Linux Editor does and draws with its Vulkan device (OpenGL Core
draws through EGL on X11, which Windows lacks), so pass `--force-vulkan` or select Vulkan in the
project's Linux graphics APIs. Windows is a build target only for now: it is not measured against
Editor references like Linux and macOS.

Contributor tooling (shared build cache, probe runners, the landing gate) is described in
[AGENTS.md](AGENTS.md) and [tools/validation/README.md](tools/validation/README.md). Release
archives are built by [.github/workflows/release.yml](.github/workflows/release.yml) from a `v*`
tag.

## License

Unbound is licensed under the [MIT License](LICENSE). Third-party code in the repository keeps its
own license:

- native libraries in `native/` (vendored or fetched at build time): PhysX (BSD-3-Clause), NvCloth
  (NVIDIA Source Code License), libvorbis/libogg (BSD-3-Clause), libtess2 and the GLU tessellator
  (SGI Free Software License B), astcenc (Apache-2.0), bc7e (Apache-2.0), crunch (zlib), AMD
  Compressonator BC4 encoder (MIT), `stb_dxt` (public domain), Mbed TLS (Apache-2.0), libxmp-lite
  (MIT), and FreeType/libpng (FreeType License / libpng);
- patched crates in `vendor/`: wgpu (MIT/Apache-2.0) and freetype-sys (MIT);
- ports, headers and data in `managed/`, `crates/` and `data/`: Box2D and Box2DSharp (MIT),
  DotRecast (zlib), Yoga (MIT), Clipper (Boost Software License), Ooura FFT (permissive), Sobol
  matrices (MIT), `SDL_GameControllerDB` (zlib), and the NVIDIA Video Codec SDK header (MIT).

Their license notices sit beside the sources, inside the file headers, or in the pinned upstream
archives fetched at build time. Release archives include `THIRD_PARTY_NOTICES.md` with the licenses
of everything they ship.

Unbound is not affiliated with or endorsed by Unity Technologies. Unity is a trademark of Unity
Technologies.
