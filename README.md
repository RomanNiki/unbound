# <img src="assets/icon.svg" width="36" height="36" align="left" alt="">Unbound

**Work on your game without Unity.** Unbound is an open-source game engine and editor for
Unity 6 projects. Open your existing project, edit scenes and prefabs, and see changes to
your C# scripts while the game runs. You can open the same files again in the Unity Editor.

![Unbound Editor showing a selected hot air balloon above floating islands, with the Hierarchy and Inspector on either side](docs/images/unbound-editor.png)

[Website](https://shaypercool.github.io/unbound-site/) · [Install](#install) ·
[Open a project](#open-a-project) · [Try the example](#try-the-example) ·
[CLI](#use) · [MCP setup](#interactive-edit-mode--mcp-setup) · [Compatibility](#feature-parity)

## Install

Install the [.NET 10 runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) first.
If you already have the .NET 10 SDK, you're ready.

**Linux x86_64 and Apple silicon Macs**

```sh
curl -fsSL https://raw.githubusercontent.com/ShayperCool/unbound/main/install.sh | sh
```

The installer checks the archive's SHA-256 checksum, installs to `~/.unbound` and links
`unbound` in `~/.local/bin`. If your shell can't find it, add that directory to your `PATH`.

**Windows x86_64**

Download `unbound-windows-x86_64.zip` from the [latest release](https://github.com/ShayperCool/unbound/releases/latest).
Extract the whole archive, then double-click `unbound\bin\unbound.exe` to open **Unbound Hub**.
To use the CLI from a terminal, add the extracted `unbound\bin` folder to your `PATH`, open a new
terminal, and run `unbound --version` to check the installation.

### Requirements

You can leave the Unity Editor closed. Unbound reads reference assemblies, built-in
packages, resources and shaders for your project's Unity version. It looks for an existing
Unity Hub installation first. If needed, it asks before downloading a Unity archive
(several GB). Unity's terms apply to those files.

<details>
<summary>Graphics, manual installation and Unity file locations</summary>

- On Linux, use Vulkan or OpenGL Core with Wayland or X11. A headless game run needs
  no display server. SDL2 enables gamepads and libopus enables audio with `--remote`.
- On macOS, use Metal. On Windows, Unbound tries Vulkan with a DirectX 12 fallback.
- All platforms have [release archives](https://github.com/ShayperCool/unbound/releases).
  Keep the unpacked directory together and launch the executable in `bin/`.
  To pin the shell installer to a release, export `UNBOUND_VERSION` with its tag before running it.
- To use a particular Unity installation, pass `--unity <path>` or set `UNBOUND_UNITY`.
  On Linux the default download cache is `~/.cache/unbound/editors/`.

</details>

## Open a project

Start **Unbound Hub** by running `unbound` with no arguments (or double-clicking
`unbound\bin\unbound.exe` on Windows).

```sh
unbound
```

1. Choose **Add from Disk**. Select the project folder containing `Assets` and `ProjectSettings`.
2. Click **Add Project**, then **Open** beside the project in the list.
3. In the Scene view, select an object and press **F** to frame it. Use **W**, **E** or **R**
   to move, rotate or scale it. Save with **Ctrl+S** or **Cmd+S**.
4. Press **Play** to try the change. Stop the game to return to editing.

Opening a project can create missing `.meta` files and a package lock. Save a clean commit
before trying Unbound on a project you care about so you can review the changes.

### Try the example

The screenshot shows [Skybell](https://github.com/ShayperCool/unbound-showcase), a small
platformer you can open in either editor. To try it in Unbound, run these commands from
a folder where you keep your projects.

```sh
git clone https://github.com/ShayperCool/unbound-showcase.git
unbound edit -p unbound-showcase
```

Open `Assets/Scenes/Skybell.unity`, select a balloon and move it above the trees.
Save the scene and reopen it in Unity to see the new position. To tour the level,
press **Play** and click **Auto-run** in the Game view.

## Use

From a project folder, run `unbound edit -p .` to go straight to the editor.
For a quick iteration on game code, use `unbound run -p .`. It starts the first
scene in Build Settings and reloads scripts and assets as you save them.

| What you want to do | Command |
| --- | --- |
| Check the project version, packages and assets | `unbound info -p .` |
| Run a specific scene | `unbound run -p . --scene Assets/Scenes/Level1.unity` |
| Compile C# without starting the game | `unbound compile -p .` |
| Run 300 frames without a window | `unbound run -p . --headless 300` |
| Run Unity Test Framework tests and get NUnit XML | `unbound test -p .` |
| Check for unsupported content | `unbound doctor -p .` |
| Find missing or stubbed Unity APIs in your code | `unbound api-gaps -p .` |

By default, `unbound run` defines `UNITY_EDITOR` like Play mode. Add `--player` to
compile as a player. Run `unbound run --help` for options including screenshots and
scripted input with `--tap`, `--type` and `--press`.

<details>
<summary>Which files does Unbound change?</summary>

Unbound saves scenes and prefabs in Unity's format. Editor scripts can also write
assets, importer settings and project settings. Opening a project can generate
missing `.meta` files and `Packages/packages-lock.json`.

Unbound keeps its caches, logs and test results in `Library/Unbound/` and a global
cache (`$XDG_CACHE_HOME/unbound` or `~/.cache/unbound` on Linux). It leaves Unity's
own `Library/` files alone. When upgrading, Unbound moves logs, test results and
editor user settings out of the old `LibraryUnbound` folder before removing it.

Use `--project-data <dir>` or `UNBOUND_PROJECT_DATA` to relocate the per-project
directory. Paths can be absolute or relative to the project. Keep them outside
`Assets/`, `Packages/`, `ProjectSettings/` and Unity's `Library/`, except for
`Library/Unbound/` itself. An in-project data directory has its own `.gitignore`.

PlayerPrefs and `Application.persistentDataPath` use the Editor's locations by default.
Override them with `--player-prefs` and `--persistent-data-path`.

</details>

## Interactive Edit Mode & MCP Setup

You and an AI agent can work in the same editor window through the Model Context
Protocol (MCP). Select an object, then ask your agent to inspect its components,
adjust a property or run a test. The connection stays open across Play mode and
C# reloads.

### Launch `unbound edit`

Run this from your project folder and point your Streamable HTTP client at
`http://127.0.0.1:7842/mcp`.

```sh
unbound edit -p . --mcp-http 127.0.0.1:7842
```

### MCP client configuration (ready-to-copy)

<details>
<summary>Let a stdio client start its own editor session</summary>

Replace the project path below. Remove `--headless` to see the editor window.

```json
{
  "mcpServers": {
    "unbound-edit": {
      "command": "unbound",
      "args": ["edit", "-p", "/path/to/your-unity-project", "--headless", "--mcp-stdio"]
    }
  }
}
```

</details>

### Capabilities

See the [editor controls](docs/EDIT_MCP.md#interactive-viewport-controls-edit-mode) and the
[MCP tool reference](docs/EDIT_MCP.md#mcp-tools-reference) for scene editing, prefab
overrides, asset imports, screenshots, input and tests.

## Feature parity

Unbound targets **Unity 6.0 (6000.0.x)**. It supports the Built-in Render Pipeline and URP 17.
HDRP, some model formats and parts of the Editor API are still unsupported. Check the
[known gaps](docs/COMPATIBILITY_GAPS.md), [editor windows](docs/EDITOR_WINDOWS.md) and
[roadmap](docs/ROADMAP.md) for details.

We compare results with the Unity 6000.0.71f1 Editor using
[reference projects](tests/projects/). The reference runs cover Linux and Apple silicon Macs.
Windows builds have less test coverage.

<details>
<summary>Full feature checklist and compatibility notes</summary>

- **[x]** matches the measured Editor cases.
- **[x] ◌** works with known edge cases or small numeric differences.
- **[ ] 🚧** is partially implemented.
- **[ ]** is unsupported.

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

</details>

## How it works

Unbound implements the Unity runtime and API in Rust and C# as a clean-room project.
It reads Unity scenes, prefabs, assets and `.meta` files directly. Game scripts run
on CoreCLR. Rust handles the player loop, rendering through wgpu, and audio mixing.
The engine uses winit for windows and input, PhysX 4.1 for 3D physics, NvCloth for
cloth and a C# port of Box2D for 2D physics. It compiles shaders from Unity shader sources.

Development uses public documentation and reference projects run in the Unity Editor.
The repository contains no Unity source code or Editor binaries. See the
[architecture guide](docs/ARCHITECTURE.md) for the engine design.

## Build from source

You need Rust (the toolchain in `rust-toolchain.toml`, installed by rustup), the .NET 10 SDK, a
C/C++ compiler, CMake and Python 3. On Linux you also need the Wayland/xkbcommon development
headers. Compatibility stubs for unimplemented Unity API surface are generated automatically at
build time from the target Unity release's reference assemblies (cached by content hash under
`target/managed-build/generated-stubs/`), so no generated API stubs are stored in Git.

```sh
cargo build --release --locked -p unbound   # also builds the managed engine into target/managed
target/release/unbound
```

On Windows (x86_64, MSVC) you need Visual Studio 2022 Build Tools with the "Desktop development
with C++" workload (MSVC and the Windows SDK), CMake, Ninja (for `shaderc-sys`), Python 3 (`python`
on `PATH`, or set `PYTHON`) and the .NET 10 SDK (found through `DOTNET_ROOT`, `%USERPROFILE%\.dotnet`,
`%ProgramFiles%\dotnet` or `PATH`). Then build from a normal PowerShell prompt:

```powershell
cargo build --release --locked -p unbound
.\target\release\unbound.exe
```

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
