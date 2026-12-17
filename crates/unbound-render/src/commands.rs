//! The rendering command stream (docs/RENDER_PROTOCOL.md): what the managed engine asks the GPU
//! to do, in order. Camera rendering, `CommandBuffer`s, `Graphics.Blit` and the other immediate
//! calls all become these commands; the renderer keeps their state (target, viewport, matrices,
//! global properties and keywords) from one command to the next, across submissions and frames.
//!
//! Encoding (little endian), one command after another: `u8 opcode` and its fields. Repeated
//! names (property names, keywords, pass tags, pipeline tags, compute paths/kernels) are defined
//! once per stream via [`op::DEFINE_STRING`] (`u32 id`, `u32 utf8_len`, UTF-8 bytes) and referenced
//! by their `u32` stream-local ID; matrices are 16 `f32`s, column-major as Unity's `Matrix4x4`.
use crate::protocol::{PropName, handle, owned::PropertyValue};
use std::cell::RefCell;
use std::sync::{Arc, Mutex, OnceLock, RwLock, RwLockReadGuard, RwLockWriteGuard};

/// A texture handle meaning "none" (no depth attachment).
pub const NO_TEXTURE: u64 = u64::MAX;

/// A contiguous `[start, start + len)` slice inside one of [`CommandBatch`]'s flat arenas.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct ArenaRange {
    pub start: u32,
    pub len: u32,
}

impl ArenaRange {
    pub const EMPTY: ArenaRange = ArenaRange { start: 0, len: 0 };

    #[inline]
    pub const fn is_empty(self) -> bool {
        self.len == 0
    }

    #[inline]
    pub const fn len(self) -> usize {
        self.len as usize
    }

    #[inline]
    fn as_usize_range(self) -> std::ops::Range<usize> {
        let start = self.start as usize;
        start..start + self.len as usize
    }
}

/// `Clear` flags.
pub mod clear {
    pub const COLOR: u8 = 1;
    pub const DEPTH: u8 = 2;
    pub const STENCIL: u8 = 4;
}

/// `Camera` flags.
pub mod camera {
    /// The screen-space overlay canvases' pass: `unity_GUIZTestMode` is Always there.
    pub const OVERLAY: u32 = 1;
    /// The draws cull the other faces (a view that mirrors, `GL.invertCulling`).
    pub const INVERT_CULLING: u32 = 2;
    /// A camera starts rendering (named `GrabPass` textures are grabbed again).
    pub const BEGIN: u32 = 4;
    /// A camera's setup (the built-in pipeline's, `SetupCameraProperties`): the camera built-ins
    /// (`_WorldSpaceCameraPos`, `_ProjectionParams`, `_ZBufferParams`, `unity_OrthoParams`,
    /// `unity_WorldToCamera`) follow these matrices; other matrix changes (blits, command
    /// buffers, GL) leave them, as Unity's do.
    pub const PROPERTIES: u32 = 8;
    /// Triangles draw as their edges (`GL.wireframe`).
    pub const WIREFRAME: u32 = 16;
    /// sRGB targets store the shader's output as it is (`GL.sRGBWrite` off).
    pub const NO_SRGB_WRITE: u32 = 32;
    /// Gizmo draws supply their batch color and transform normals as directions.
    pub const GIZMO: u32 = 64;
    /// An explicit sRGB write to the OpenGL Core window framebuffer in a Gamma project.
    pub const GAMMA_FRAMEBUFFER_SRGB: u32 = 128;
    /// Triangles draw as points at their vertices (for GI material texture corners on Vulkan).
    pub const POINT_MODE: u32 = 256;
    /// Explicit camera `[near, far]` clip planes follow `flags` (NativeApi 111).
    pub const CLIP_PLANES: u32 = 512;
}

/// Whether a draw's color is a renderer's own color (SpriteRenderer.color, a tilemap cell's,
/// SpriteShapeRenderer.color), and where it reaches the shader (matches the Unity 6000.0.71f1
/// Editor, tests/projects/vertexcolors).
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum DrawTint {
    /// The color multiplies the vertex color as it is.
    #[default]
    None,
    /// A renderer's color of the vertices: `unity_SpriteColor` as it is, the vertex color
    /// left alone, for a program that declares it (read or not); else the vertex color times the color as
    /// bytes (each channel clamped to 0..1, times 255, rounded half up).
    Vertices,
    /// A renderer's color of the constants alone: `unity_SpriteColor` for a program that
    /// declares it (the draw's `_RendererColor` is then not set), the draw's `_RendererColor`
    /// for the others; the vertex color is left alone.
    Constant,
}

impl DrawTint {
    const VERTICES: u8 = 8;
    const CONSTANT: u8 = 16;

    fn from_flags(flags: u8) -> DrawTint {
        if flags & Self::VERTICES != 0 {
            DrawTint::Vertices
        } else if flags & Self::CONSTANT != 0 {
            DrawTint::Constant
        } else {
            DrawTint::None
        }
    }

    fn flags(self) -> u8 {
        match self {
            DrawTint::None => 0,
            DrawTint::Vertices => Self::VERTICES,
            DrawTint::Constant => Self::CONSTANT,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Draw {
    pub mesh: u64,
    pub submesh: i32,
    pub material: u64,
    /// A pass of the material's shader, or [`FORWARD_PASSES`], [`ALL_PASSES`], [`TAGGED_PASSES`].
    pub pass: i32,
    pub model: [f32; 16],
    /// Multiplies the vertex color (a CanvasRenderer's color and alpha), unless [`Draw::tint`]
    /// says otherwise.
    pub color: [f32; 4],
    /// Whether `color` is a renderer's own color, and where it goes.
    pub tint: DrawTint,
    /// Overrides the material's `_MainTex` (a sprite's or CanvasRenderer's texture); 0: none.
    pub main_texture: u64,
    /// Pixels, origin bottom-left: a scissor rectangle within the viewport.
    pub clip: Option<[f32; 4]>,
    /// Keep the submitted winding instead of correcting a negative model determinant.
    pub raw_winding: bool,
    /// A model reflection already baked into the submitted vertices.
    pub flip_winding: bool,
    /// Per-draw properties over the material's (`MaterialPropertyBlock`), stored in
    /// [`CommandBatch::properties`].
    pub properties: ArenaRange,
}

/// Mesh-owned GPU streams and the layout used to translate them for drawing.
#[derive(Debug, Clone, PartialEq)]
pub struct MeshBuffers {
    pub mesh: u64,
    pub source_slot: u8,
    pub vertex_mask: u32,
    pub vertices: u32,
    pub streams: [(u64, u32); 4],
    /// Attribute, format, dimension, stream, in attribute order.
    pub attributes: Vec<[u32; 4]>,
    pub indices: u64,
    pub index_size: u32,
    pub index_count: u32,
    /// Source index start, count, topology, in draw order.
    pub submeshes: Vec<[u32; 3]>,
}

/// Buffer usage flags (GraphicsBuffer.Target's).
pub mod buffer {
    pub const VERTEX: u32 = 1;
    pub const INDEX: u32 = 2;
    pub const STRUCTURED: u32 = 16;
    pub const RAW: u32 = 32;
    pub const APPEND: u32 = 64;
    pub const COUNTER: u32 = 128;
    pub const INDIRECT_ARGUMENTS: u32 = 256;
    pub const CONSTANT: u32 = 512;
}

/// A renderer list's `RenderStateBlock`: the parts of the passes' render state it overrides
/// (Unity's enum values).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct StateOverride {
    /// `RenderStateMask`: 1 blend, 2 raster, 4 depth, 8 stencil; 16 culling alone.
    pub mask: u32,
    /// Target 0: write mask, source and destination color, source and destination alpha blend
    /// modes, color and alpha blend operations.
    pub blend: [u8; 7],
    pub cull: u8,
    pub offset_units: i32,
    pub offset_factor: f32,
    pub conservative: bool,
    pub zwrite: bool,
    pub ztest: u8,
    pub stencil_enabled: bool,
    pub stencil_ref: u8,
    pub stencil_read_mask: u8,
    pub stencil_write_mask: u8,
    /// Front faces: compare, pass, fail, depth fail; then back faces.
    pub stencil: [u8; 8],
}

pub mod state_mask {
    pub const BLEND: u32 = 1;
    pub const RASTER: u32 = 2;
    pub const DEPTH: u32 = 4;
    pub const STENCIL: u32 = 8;
    /// Unbound's own: the raster state's culling alone (a TwoSided shadow caster's).
    pub const CULL: u32 = 16;
    /// Unbound's own: the engine's stencil bits (the override's reference) written on every
    /// pixel a pass draws, with no stencil test, beside the bits of the pass's own stencil
    /// reference the override's read mask keeps (the deferred G-buffer pass's, NativeApi 90).
    pub const ENGINE_STENCIL: u32 = 32;
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct Dispatch {
    /// The `.compute` file, as the engine's working directory sees it.
    pub file: PropName,
    pub kernel: PropName,
    /// Keyword names stored in [`CommandBatch::names`].
    pub keywords: ArenaRange,
    pub groups: [u32; 3],
    /// The thread group counts read on the GPU instead: three `u32`s of a buffer (its handle)
    /// at a byte offset (`ComputeShader.DispatchIndirect`, render protocol 7).
    pub indirect: Option<(u64, u32)>,
    /// Dispatch properties stored in [`CommandBatch::properties`].
    pub properties: ArenaRange,
}

/// [`Draw::pass`]: the passes the built-in forward renderer draws.
pub const FORWARD_PASSES: i32 = -1;
/// [`Draw::pass`]: every pass of the SubShader.
pub const ALL_PASSES: i32 = -2;
/// [`Draw::pass`]: the passes whose `LightMode` is one of the [`Command::PassTags`].
pub const TAGGED_PASSES: i32 = -3;

/// A BatchRendererGroup draw's DOTS instancing state ([`Command::DotsDraw`]).
#[derive(Debug, Clone, Copy, PartialEq, Default)]
pub struct DotsDraw {
    /// What the shader library reads of the draw from the `z` and `w` of the first four visible
    /// instance elements, in that order: the rendering layer mask, the DOTS instancing flags
    /// ([`DOTS_FLAG_FLIP_WINDING`], ...), the mesh's bounds centre and extent (float bits).
    pub header: [u32; DOTS_HEADER_WORDS],
    pub window_offset: u32,
    pub window_size: u32,
    /// An indirect command's visible instances: their offset in the buffer bound as
    /// `unity_DOTSInstancing_IndirectInstanceVisibility` with bit 31 set, which the shader library
    /// reads from the first visible instance element's `y`; 0 for a direct command.
    pub indirect: u32,
    /// The visible instances' indices in the batch, stored in [`CommandBatch::visible`].
    pub visible: ArenaRange,
}

/// The instances one draw takes: the length of the visible instance array DOTS instancing
/// shaders declare (`unity_DOTSVisibleInstances[256]`); larger commands are split.
pub const MAX_DOTS_INSTANCES: usize = 256;
/// The words of [`DotsDraw::header`].
pub const DOTS_HEADER_WORDS: usize = 8;
/// [`DotsDraw::header`]'s flags word.
pub const DOTS_HEADER_FLAGS: usize = 1;
/// The DOTS instancing flag of mirrored instances (`kDOTSInstancingFlagFlipWinding`).
pub const DOTS_FLAG_FLIP_WINDING: u32 = 1;

/// [`Command::DrawShape`]'s topology: the drawn submesh's own.
pub const DRAW_SHAPE_MESH_TOPOLOGY: u8 = 0xFF;
/// [`Command::DrawShape`]'s topologies (`MeshTopology` values): the topologies a mesh's indices
/// can be read as (quads are not among them: no device draws them).
pub const DRAW_SHAPE_TRIANGLES: u8 = 0;
pub const DRAW_SHAPE_LINES: u8 = 3;
pub const DRAW_SHAPE_LINE_STRIP: u8 = 4;
pub const DRAW_SHAPE_POINTS: u8 = 5;

/// [`InstancedBatch::flags`] bit: per-instance `unity_LightmapST` (`float4`) follows the models.
pub const INSTANCED_BATCH_HAS_LIGHTMAP_ST: u8 = 1;
/// [`InstancedBatch::flags`] bit: per-instance `unity_LODFade.xy` (`float2`) follows the models
/// (and optional lightmap STs).
pub const INSTANCED_BATCH_HAS_LOD_FADE: u8 = 2;
/// [`InstancedBatch::flags`] bit: per-instance `_TerrainPatchInstanceData` (`float4`) follows.
pub const INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA: u8 = 4;
/// [`InstancedBatch::flags`] bit: batch represents still renderers in a `MotionVectors` pass,
/// so fallback per-instance draws bind each instance's current model as `unity_MatrixPreviousM`.
pub const INSTANCED_BATCH_STILL_MOTION: u8 = 8;

/// [`op::DRAW`] flag bit: reuse the previous draw's property list in this stream (0 property bytes
/// follow).
pub const DRAW_FLAG_REUSE_PROPERTIES: u8 = 32;

/// Per-instance payload for a hardware GPU instanced draw batch (`Command::InstancedBatch`).
///
/// Layout inside [`CommandBatch::floats`]:
/// - `16 * count` floats: column-major `Matrix4x4` per instance (`unity_ObjectToWorldArray`)
/// - optional `4 * count` floats when [`INSTANCED_BATCH_HAS_LIGHTMAP_ST`] is set
/// - optional `2 * count` floats when [`INSTANCED_BATCH_HAS_LOD_FADE`] is set
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct InstancedBatch {
    pub count: u32,
    pub flags: u8,
    pub floats: ArenaRange,
}

impl InstancedBatch {
    /// Expected float count for `count` instances and `flags`.
    pub fn float_count(count: usize, flags: u8) -> Option<usize> {
        let mut stride = 16usize;
        if flags & INSTANCED_BATCH_HAS_LIGHTMAP_ST != 0 {
            stride += 4;
        }
        if flags & INSTANCED_BATCH_HAS_LOD_FADE != 0 {
            stride += 2;
        }
        if flags & INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA != 0 {
            stride += 4;
        }
        count.checked_mul(stride)
    }
}

#[derive(Debug, Clone, PartialEq)]
pub enum Command {
    /// Publish a multisampled target for later readback and compute reads.
    ResolveTexture {
        texture: u64,
        destination: u64,
    },
    /// Copy opaque color from the screen or a camera's intermediate into a resolved image.
    ResolveFramebuffer {
        source: u64,
        destination: u64,
        retained: bool,
        screen_camera: bool,
        /// A partial camera's display rectangle (x, y, width, height).
        screen_rect: Option<[i32; 4]>,
    },
    /// Filter the lower mip levels of a render target.
    GenerateMips {
        texture: u64,
    },
    /// A frame starts: the screen's size and the project's color space (0 gamma, 1 linear).
    BeginFrame {
        screen_width: i32,
        screen_height: i32,
        color_space: i32,
        /// Present a fixed Game view with its default uniform zoom; otherwise fill the window.
        fixed_game_view: bool,
    },
    /// The frame is complete: the screen is shown.
    EndFrame,
    /// Draws go into `color` (0: the screen; [`NO_TEXTURE`]: nowhere, as a None target binds
    /// nothing) and `depth` (0: the color target's own depth buffer, [`NO_TEXTURE`]: none), and
    /// into `extra` colors (stored in [`CommandBatch::targets`]) at the next outputs (multiple
    /// render targets: a fragment program's SV_Target1, ...). The viewport becomes the whole
    /// target.
    SetTarget {
        color: u64,
        depth: u64,
        mip: i32,
        slice: i32,
        extra: ArenaRange,
    },
    /// How the next `Draw` runs: `instances` instances, or with its counts read on the GPU from
    /// `args` (a buffer handle; 0: none) at `offset` — indexed (index count, instance count, first
    /// index, base vertex, first instance: DrawMeshInstancedIndirect) or not (vertex count,
    /// instance count, first vertex, first instance: DrawProceduralIndirect).
    /// The next draw is instance `index` of a mesh-instancing call of `count` instances
    /// (render protocols 11, 12; the count NativeApi 65): its first logical instance, and the
    /// element its scalar uniforms take from the draw's property arrays.
    MeshInstance {
        index: u32,
        count: u32,
    },
    /// Multiplies later direct draws, across submissions. Zero resets it to one.
    InstanceMultiplier(u32),
    /// The render texture that stands for the screen while a screen camera draws into it (0:
    /// none): it is stored as the screen is (NativeApi 50).
    ScreenStandIn(u64),
    /// The next draw is a BatchRendererGroup draw command's (NativeApi 60): its material's DOTS
    /// instancing variant, one instance per visible instance index, with the draw's header and
    /// the window of its batch's buffer a constant buffer reads (offset and size in bytes; size 0:
    /// the whole buffer).
    DotsDraw(DotsDraw),
    DrawSetup {
        instances: u32,
        args: u64,
        offset: u32,
        indexed: bool,
    },
    /// The indices the next `Draw` reads instead of its mesh's (`Graphics.RenderPrimitivesIndexed`,
    /// render protocol 8, NativeApi 17): `count` indices of `size` bytes (2; 4 from render
    /// protocol 10, NativeApi 22) from index `first` of a buffer (its handle), drawn with base
    /// vertex 0, or the draw's arguments' when indirect.
    DrawIndices {
        buffer: u64,
        size: u8,
        first: u32,
        count: u32,
    },
    /// The next `Draw` is a hardware GPU instanced batch of `count` instances carrying per-instance
    /// transform matrices (and optional lightmap ST / LOD fade) in [`CommandBatch::floats`].
    InstancedBatch(InstancedBatch),
    /// Overrides the next `Draw`'s index range directly (`first_index..first_index+index_count`,
    /// `base_vertex`), used to merge contiguous static-batched submeshes into one indexed draw.
    DrawIndexRange {
        first_index: u32,
        index_count: u32,
        base_vertex: i32,
    },
    /// Mirrors `GraphicsSettings.useScriptableRenderPipelineBatching`: enables per-material state
    /// deduplication across consecutive draws sharing the same material and pass state.
    SrpBatching(bool),
    /// Tags the active frame as Scene View (`true`) or Game View (`false`) for multi-viewport
    /// editor overlays.
    ViewportTag(bool),
    /// How the next `Draw` reads its indices (NativeApi 85): as `topology` (a `MeshTopology`
    /// value, [`DRAW_SHAPE_TRIANGLES`], [`DRAW_SHAPE_LINES`], [`DRAW_SHAPE_LINE_STRIP`] or
    /// [`DRAW_SHAPE_POINTS`];
    /// [`DRAW_SHAPE_MESH_TOPOLOGY`]: its submesh's own), with `base_vertex` added to the indices a
    /// `DrawIndices` gives it (else 0), and at most the first `count` of its submesh's indices (0:
    /// all of them). BatchRendererGroup's indirect commands of a mesh read as lines or points,
    /// and its procedural commands' base vertex and vertex count over a shared stand-in.
    DrawShape {
        topology: u8,
        base_vertex: i32,
        count: u32,
    },
    /// Clears the viewport of the target ([`clear`] flags).
    Clear {
        flags: u8,
        color: [f32; 4],
        depth: f32,
        stencil: u32,
    },
    /// Pixels (x, y, width, height), origin bottom-left.
    Viewport([f32; 4]),
    /// The view (`worldToCameraMatrix`) and projection (OpenGL convention) of the draws that
    /// follow; [`camera`] flags, plus optional exact `[near, far]` clip planes when
    /// [`camera::CLIP_PLANES`] is set.
    Camera {
        view: [f32; 16],
        projection: [f32; 16],
        flags: u32,
        clip_planes: Option<[f32; 2]>,
    },
    /// A global shader property (`Shader.SetGlobal*`).
    Global(PropName, PropertyValue),
    /// A global shader keyword on or off.
    Keyword(PropName, bool),
    /// The active render pipeline's tag (`Shader.globalRenderPipeline`, empty for the built-in
    /// one): materials draw with the first SubShader whose `RenderPipeline` tag is it or absent.
    RenderPipeline(PropName),
    /// The `LightMode` tags (stored in [`CommandBatch::names`]) that [`Draw`]s with pass
    /// [`TAGGED_PASSES`] draw the passes of, in order (an untagged pass is `SRPDefaultUnlit`).
    PassTags(ArenaRange),
    /// `CommandBuffer.SetGlobalDepthBias`: depth bias units and slope factor added to every
    /// draw's `Offset` until changed (reset each frame).
    DepthBias {
        bias: f32,
        slope: f32,
    },
    /// The render state overrides of the draws that follow, until changed (`None`: the passes'
    /// own; reset each frame).
    StateOverride(Option<StateOverride>),
    /// The project's color space (0 gamma, 1 linear) for what follows, before any frame begins
    /// (a camera rendered from `Start`); [`Command::BeginFrame`] repeats it.
    ColorSpace(i32),
    /// The global anisotropic filtering: `mode` 0 disable, 1 each texture's level, 2 forced to at
    /// least `forced_min`; every level at most `global_max`.
    Anisotropy {
        mode: i32,
        forced_min: i32,
        global_max: i32,
    },
    /// The quality level's texture mipmap limit (`QualitySettings.globalTextureMipmapLimit`,
    /// never negative): how many top mips the textures that follow it drop, each at most its own
    /// limit (`texture-mipmap-limit`).
    MipmapLimit(i32),
    /// Toggles depth-comparison sampling (and optionally filter mode: `None` = unchanged,
    /// `Some(0..=2)` = Point/Bilinear/Trilinear) on a depth-only render texture
    /// (`CommandBuffer.SetShadowSamplingMode`, `RenderTexture.SetShadowSamplingMode`).
    SetShadowSamplingMode {
        texture: u64,
        compare: bool,
        filter: Option<i32>,
    },
    /// Pipeline-level default `unity_RenderingLayer.x` bitmask (0 for Built-in RP on measured
    /// releases, 1 for SRP / unmeasured releases), updated only on pipeline mode changes.
    DefaultRenderingLayer(u32),
    /// Signals a GPU graphics fence sequence (`GraphicsFence` / `CommandBuffer.CreateGraphicsFence`)
    /// in stream order once every earlier GPU command has completed on the device queue.
    SignalFence(u64),
    Draw(Draw),
    /// A buffer (GraphicsBuffer, ComputeBuffer) of `size` bytes, zeroed; [`buffer`] usage flags.
    MeshBuffers(Box<MeshBuffers>),
    CreateBuffer {
        handle: u64,
        size: u64,
        usage: u32,
    },
    /// Bytes written into a buffer at an offset, stored in [`CommandBatch::bytes`].
    BufferData {
        handle: u64,
        offset: u64,
        data: ArenaRange,
    },
    ReleaseBuffer(u64),
    /// Copies `size` bytes from one buffer to another (`Graphics.CopyBuffer`, render protocol 7).
    CopyBuffer {
        source: u64,
        source_offset: u64,
        destination: u64,
        destination_offset: u64,
        size: u64,
    },
    /// Sets the hidden counter of an Append or Counter buffer (`SetCounterValue`, render
    /// protocol 7).
    SetCounter {
        buffer: u64,
        value: u32,
    },
    /// Writes the hidden counter of an Append or Counter buffer, a `u32`, into another buffer at
    /// a byte offset (`CopyCount`, render protocol 7).
    CopyCounter {
        source: u64,
        destination: u64,
        offset: u32,
    },
    /// Runs a compute kernel of a `.compute` file over thread groups, with the dispatch's
    /// properties (uniform values, buffers, textures, RW texture mips) over the global ones.
    Dispatch(Dispatch),
    /// Copies texels: a rectangle (x, y, width, height; a negative width: the whole level) of a
    /// slice and mip of `source` to `destination` at (x, y).
    CopyTexture {
        source: u64,
        source_slice: i32,
        source_mip: i32,
        source_rect: [i32; 4],
        destination: u64,
        destination_slice: i32,
        destination_mip: i32,
        destination_x: i32,
        destination_y: i32,
    },
    /// Copies the whole depth buffer of `source` into `destination`'s (0: the screen's), of the
    /// same size; between sample counts each destination sample takes the source's sample of its
    /// index, or its only one (render protocol 9). The destination's stencil is cleared.
    CopyDepth {
        source: u64,
        destination: u64,
    },
    /// Copies the alpha channel of `source` (RGBA8, slice 0, mip 0) into `destination` (`Alpha8`,
    /// `destination_slice`, mip 0) for `Graphics.ConvertTexture` on devices where `Alpha8` targets
    /// write the alpha channel (NativeApi 112).
    CopyTextureAlpha {
        source: u64,
        destination: u64,
        destination_slice: i32,
    },
    /// Desaturates and dims the color attachment of `target` (0: current screen) in place without
    /// modifying its depth buffer (used by Editor Prefab Stage In-Context `GreyedOut` mode).
    DesaturateTarget {
        target: u64,
        saturation: f32,
        brightness: f32,
        tint: [f32; 4],
    },
    /// Publishes an existing GPU texture (`Texture2D` or offscreen `RenderTexture`, `0` to clear)
    /// into the native Editor Asset Preview slot (`is_thumbnail == false`) or Project Browser
    /// Thumbnail slot (`is_thumbnail == true`) with zero CPU readback.
    PublishEditorPreview {
        handle: u64,
        is_render_target: bool,
        is_thumbnail: bool,
    },
    /// Composites a crisp screen-space selection silhouette outline from `mask` (R = primary
    /// selection, G = child selection) over `target` (0: current screen) without modifying depth.
    SelectionOutline {
        target: u64,
        mask: u64,
        primary_color: [f32; 4],
        child_color: [f32; 4],
        thickness: f32,
    },
    /// A native plugin's rendering callback (NativeApi 41): it runs when the work before it is
    /// done, with the current target bound for the plugin, before the work after it.
    Plugin(PluginCall),
}

/// The callbacks of [`Command::Plugin`]: `callback` is the plugin's function.
#[derive(Debug, Clone, PartialEq)]
pub enum PluginCall {
    /// `UnityRenderingEvent(id)` (`GL.IssuePluginEvent`, `CommandBuffer.IssuePluginEvent`).
    Event { callback: u64, id: i32 },
    /// `UnityRenderingEventAndData(id, data)` (`CommandBuffer.IssuePluginEventAndData`).
    EventAndData { callback: u64, id: i32, data: u64 },
    /// `CommandBuffer.IssuePluginCustomTextureUpdateV1`/`V2` of a texture: the update's begin
    /// and end events around the upload of the data the plugin gives, with the texture's
    /// `UnityRenderingExtTextureFormat` and bytes per pixel.
    TextureUpdate {
        callback: u64,
        texture: u64,
        user_data: u32,
        v2: bool,
        format: u32,
        bytes_per_pixel: u32,
    },
    /// `CommandBuffer.IssuePluginCustomBlit`: the source's texture ID (0: none) and the
    /// destination's render buffer pointer, as the plugin receives them.
    CustomBlit {
        callback: u64,
        command: u32,
        source: u32,
        destination: u64,
        param: u32,
        flags: u32,
    },
}

/// A decoded rendering command batch owning flat arenas for variable-length command payloads.
///
/// Backing vectors are recycled across frames through a bounded pool when dropped, avoiding
/// per-command heap allocations on the game thread and corresponding remote frees on the render
/// thread in steady state.
#[derive(Default)]
pub struct CommandBatch {
    commands: Vec<Command>,
    properties: Vec<(PropName, PropertyValue)>,
    names: Vec<PropName>,
    visible: Vec<u32>,
    targets: Vec<u64>,
    bytes: Vec<u8>,
    floats: Vec<f32>,
}

struct PooledStorage {
    commands: Vec<Command>,
    properties: Vec<(PropName, PropertyValue)>,
    names: Vec<PropName>,
    visible: Vec<u32>,
    targets: Vec<u64>,
    bytes: Vec<u8>,
    floats: Vec<f32>,
}

const MAX_POOLED_BATCHES: usize = 8;
const MAX_POOL_COMMANDS: usize = 65_536;
const MAX_POOL_PROPERTIES: usize = 262_144;
const MAX_POOL_NAMES: usize = 8_192;
const MAX_POOL_VISIBLE: usize = 65_536;
const MAX_POOL_TARGETS: usize = 1_024;
const MAX_POOL_BYTES: usize = 4 * 1024 * 1024;
const MAX_POOL_FLOATS: usize = 262_144;

fn batch_pool() -> &'static Mutex<Vec<PooledStorage>> {
    static POOL: OnceLock<Mutex<Vec<PooledStorage>>> = OnceLock::new();
    POOL.get_or_init(|| Mutex::new(Vec::with_capacity(MAX_POOLED_BATCHES)))
}

impl CommandBatch {
    /// Creates an empty batch without touching the recycling pool.
    pub fn new() -> Self {
        Self::default()
    }

    /// Acquires a recycled batch from the pool (or an empty one if none is cached).
    pub fn acquire() -> Self {
        let pooled = batch_pool().lock().unwrap_or_else(|e| e.into_inner()).pop();
        match pooled {
            Some(s) => Self {
                commands: s.commands,
                properties: s.properties,
                names: s.names,
                visible: s.visible,
                targets: s.targets,
                bytes: s.bytes,
                floats: s.floats,
            },
            None => Self::new(),
        }
    }

    #[inline]
    pub fn commands(&self) -> &[Command] {
        &self.commands
    }

    #[inline]
    pub fn properties(&self, range: ArenaRange) -> &[(PropName, PropertyValue)] {
        &self.properties[range.as_usize_range()]
    }

    #[inline]
    pub fn names(&self, range: ArenaRange) -> &[PropName] {
        &self.names[range.as_usize_range()]
    }

    #[inline]
    pub fn visible(&self, range: ArenaRange) -> &[u32] {
        &self.visible[range.as_usize_range()]
    }

    #[inline]
    pub fn targets(&self, range: ArenaRange) -> &[u64] {
        &self.targets[range.as_usize_range()]
    }

    #[inline]
    pub fn bytes(&self, range: ArenaRange) -> &[u8] {
        &self.bytes[range.as_usize_range()]
    }

    #[inline]
    pub fn floats(&self, range: ArenaRange) -> &[f32] {
        &self.floats[range.as_usize_range()]
    }

    #[inline]
    pub fn push(&mut self, command: Command) {
        self.commands.push(command);
    }

    pub fn push_properties(
        &mut self,
        props: impl IntoIterator<Item = (PropName, PropertyValue)>,
    ) -> ArenaRange {
        let start = self.properties.len() as u32;
        self.properties.extend(props);
        let len = (self.properties.len() as u32) - start;
        ArenaRange { start, len }
    }

    pub fn push_names(&mut self, names: impl IntoIterator<Item = PropName>) -> ArenaRange {
        let start = self.names.len() as u32;
        self.names.extend(names);
        let len = (self.names.len() as u32) - start;
        ArenaRange { start, len }
    }

    pub fn push_visible(&mut self, visible: &[u32]) -> ArenaRange {
        let start = self.visible.len() as u32;
        self.visible.extend_from_slice(visible);
        ArenaRange {
            start,
            len: visible.len() as u32,
        }
    }

    pub fn push_targets(&mut self, targets: &[u64]) -> ArenaRange {
        let start = self.targets.len() as u32;
        self.targets.extend_from_slice(targets);
        ArenaRange {
            start,
            len: targets.len() as u32,
        }
    }

    pub fn push_bytes(&mut self, data: &[u8]) -> ArenaRange {
        let start = self.bytes.len() as u32;
        self.bytes.extend_from_slice(data);
        ArenaRange {
            start,
            len: data.len() as u32,
        }
    }

    pub fn push_floats(&mut self, data: &[f32]) -> ArenaRange {
        let start = self.floats.len() as u32;
        self.floats.extend_from_slice(data);
        ArenaRange {
            start,
            len: data.len() as u32,
        }
    }
}

impl std::ops::Deref for CommandBatch {
    type Target = [Command];

    #[inline]
    fn deref(&self) -> &[Command] {
        &self.commands
    }
}

impl From<Vec<Command>> for CommandBatch {
    fn from(commands: Vec<Command>) -> Self {
        Self {
            commands,
            properties: Vec::new(),
            names: Vec::new(),
            visible: Vec::new(),
            targets: Vec::new(),
            bytes: Vec::new(),
            floats: Vec::new(),
        }
    }
}

impl std::fmt::Debug for CommandBatch {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        std::fmt::Debug::fmt(&self.commands, f)
    }
}

impl PartialEq for CommandBatch {
    fn eq(&self, other: &Self) -> bool {
        if self.commands.len() != other.commands.len() {
            return false;
        }
        self.commands
            .iter()
            .zip(&other.commands)
            .all(|(a, b)| match (a, b) {
                (
                    Command::SetTarget {
                        color: c1,
                        depth: d1,
                        mip: m1,
                        slice: s1,
                        extra: e1,
                    },
                    Command::SetTarget {
                        color: c2,
                        depth: d2,
                        mip: m2,
                        slice: s2,
                        extra: e2,
                    },
                ) => {
                    c1 == c2
                        && d1 == d2
                        && m1 == m2
                        && s1 == s2
                        && self.targets(*e1) == other.targets(*e2)
                }
                (Command::DotsDraw(d1), Command::DotsDraw(d2)) => {
                    d1.header == d2.header
                        && d1.window_offset == d2.window_offset
                        && d1.window_size == d2.window_size
                        && d1.indirect == d2.indirect
                        && self.visible(d1.visible) == other.visible(d2.visible)
                }
                (Command::InstancedBatch(b1), Command::InstancedBatch(b2)) => {
                    b1.count == b2.count
                        && b1.flags == b2.flags
                        && self.floats(b1.floats) == other.floats(b2.floats)
                }
                (Command::PassTags(t1), Command::PassTags(t2)) => {
                    self.names(*t1) == other.names(*t2)
                }
                (Command::Draw(d1), Command::Draw(d2)) => {
                    d1.mesh == d2.mesh
                        && d1.submesh == d2.submesh
                        && d1.material == d2.material
                        && d1.pass == d2.pass
                        && d1.model == d2.model
                        && d1.color == d2.color
                        && d1.tint == d2.tint
                        && d1.main_texture == d2.main_texture
                        && d1.clip == d2.clip
                        && d1.raw_winding == d2.raw_winding
                        && d1.flip_winding == d2.flip_winding
                        && self.properties(d1.properties) == other.properties(d2.properties)
                }
                (
                    Command::BufferData {
                        handle: h1,
                        offset: o1,
                        data: d1,
                    },
                    Command::BufferData {
                        handle: h2,
                        offset: o2,
                        data: d2,
                    },
                ) => h1 == h2 && o1 == o2 && self.bytes(*d1) == other.bytes(*d2),
                (Command::Dispatch(d1), Command::Dispatch(d2)) => {
                    d1.file == d2.file
                        && d1.kernel == d2.kernel
                        && d1.groups == d2.groups
                        && d1.indirect == d2.indirect
                        && self.names(d1.keywords) == other.names(d2.keywords)
                        && self.properties(d1.properties) == other.properties(d2.properties)
                }
                _ => a == b,
            })
    }
}

impl Drop for CommandBatch {
    fn drop(&mut self) {
        if self.commands.capacity() == 0
            && self.properties.capacity() == 0
            && self.names.capacity() == 0
            && self.visible.capacity() == 0
            && self.targets.capacity() == 0
            && self.bytes.capacity() == 0
            && self.floats.capacity() == 0
        {
            return;
        }
        self.commands.clear();
        self.properties.clear();
        self.names.clear();
        self.visible.clear();
        self.targets.clear();
        self.bytes.clear();
        self.floats.clear();
        fn take_bounded<T>(v: &mut Vec<T>, max: usize) -> Vec<T> {
            let taken = std::mem::take(v);
            if taken.capacity() > max {
                Vec::new()
            } else {
                taken
            }
        }
        let storage = PooledStorage {
            commands: take_bounded(&mut self.commands, MAX_POOL_COMMANDS),
            properties: take_bounded(&mut self.properties, MAX_POOL_PROPERTIES),
            names: take_bounded(&mut self.names, MAX_POOL_NAMES),
            visible: take_bounded(&mut self.visible, MAX_POOL_VISIBLE),
            targets: take_bounded(&mut self.targets, MAX_POOL_TARGETS),
            bytes: take_bounded(&mut self.bytes, MAX_POOL_BYTES),
            floats: take_bounded(&mut self.floats, MAX_POOL_FLOATS),
        };
        let mut pool = batch_pool().lock().unwrap_or_else(|e| e.into_inner());
        if pool.len() < MAX_POOLED_BATCHES {
            pool.push(storage);
        }
    }
}

/// [`Command::Plugin`]'s kinds on the wire.
mod plugin_kind {
    pub const EVENT: u8 = 0;
    pub const EVENT_AND_DATA: u8 = 1;
    pub const TEXTURE_UPDATE_V1: u8 = 2;
    pub const TEXTURE_UPDATE_V2: u8 = 3;
    pub const CUSTOM_BLIT: u8 = 4;
}

mod op {
    pub const BEGIN_FRAME: u8 = 1;
    pub const END_FRAME: u8 = 2;
    pub const SET_TARGET: u8 = 3;
    pub const CLEAR: u8 = 4;
    pub const VIEWPORT: u8 = 5;
    pub const CAMERA: u8 = 6;
    pub const GLOBAL: u8 = 7;
    pub const KEYWORD: u8 = 8;
    pub const DRAW: u8 = 9;
    pub const COPY_TEXTURE: u8 = 10;
    pub const CREATE_BUFFER: u8 = 11;
    pub const BUFFER_DATA: u8 = 12;
    pub const RELEASE_BUFFER: u8 = 13;
    pub const DISPATCH: u8 = 14;
    pub const RENDER_PIPELINE: u8 = 15;
    pub const PASS_TAGS: u8 = 16;
    pub const DEPTH_BIAS: u8 = 17;
    pub const STATE_OVERRIDE: u8 = 18;
    pub const COLOR_SPACE: u8 = 19;
    pub const ANISOTROPY: u8 = 20;
    pub const SET_TARGETS: u8 = 21;
    pub const DRAW_SETUP: u8 = 22;
    pub const GENERATE_MIPS: u8 = 23;
    // Render protocol 7.
    pub const COPY_BUFFER: u8 = 24;
    pub const SET_COUNTER: u8 = 25;
    pub const COPY_COUNTER: u8 = 26;
    pub const DISPATCH_INDIRECT: u8 = 27;
    // Render protocol 8 (NativeApi 17).
    pub const DRAW_INDICES: u8 = 28;
    // Render protocol 9 (NativeApi 19).
    pub const COPY_DEPTH: u8 = 29;
    pub const MESH_INSTANCE: u8 = 30;
    pub const MESH_BUFFERS: u8 = 31;
    pub const INSTANCE_MULTIPLIER: u8 = 32;
    // NativeApi 39.
    pub const RESOLVE_TEXTURE: u8 = 33;
    // NativeApi 41.
    pub const PLUGIN: u8 = 34;
    // NativeApi 50.
    pub const SCREEN_STAND_IN: u8 = 35;
    // NativeApi 60.
    pub const DOTS_DRAW: u8 = 36;
    // NativeApi 85.
    pub const DRAW_SHAPE: u8 = 37;
    // NativeApi 94.
    pub const RESOLVE_FRAMEBUFFER: u8 = 38;
    // NativeApi 97.
    pub const MIPMAP_LIMIT: u8 = 39;
    // NativeApi 102.
    pub const SHADOW_SAMPLING_MODE: u8 = 40;
    // NativeApi 104.
    pub const DEFAULT_RENDERING_LAYER: u8 = 41;
    // NativeApi 109.
    pub const SIGNAL_FENCE: u8 = 42;
    // NativeApi 112.
    pub const COPY_TEXTURE_ALPHA: u8 = 43;
    /// Stream-local string definition (`u32 id`, `u32 utf8_len`, UTF-8 bytes); IDs count densely
    /// from `0` in each submitted stream and are referenced by `u32` in later commands of the same
    /// stream.
    pub const DEFINE_STRING: u8 = 44;
    /// Hardware GPU instanced batch payload preceding a `DRAW` command.
    pub const INSTANCED_BATCH: u8 = 45;
    /// Explicit index range `(first_index, index_count, base_vertex)` for the next `DRAW`.
    pub const DRAW_INDEX_RANGE: u8 = 46;
    /// Toggles `GraphicsSettings.useScriptableRenderPipelineBatching` on the render executor.
    pub const SRP_BATCHING: u8 = 47;
    /// Tags the current frame as Scene View (`1`) or Game View (`0`).
    pub const VIEWPORT_TAG: u8 = 48;
    /// Desaturates and dims the color attachment of a render target without modifying depth.
    pub const DESATURATE_TARGET: u8 = 49;
    pub const PUBLISH_EDITOR_PREVIEW: u8 = 50;
    /// Composites a screen-space selection silhouette outline from a mask texture onto a target.
    pub const SELECTION_OUTLINE: u8 = 51;
}

/// The sizes of a `DrawIndices` index on the wire: 16-bit indices, and 32-bit ones from render
/// protocol 10 ([`INDEX32_DRAWS`]).
pub const DRAW_INDEX_SIZE: u8 = 2;
pub const DRAW_INDEX32_SIZE: u8 = 4;

/// Render protocol 8 is NativeApi 18's (17's alone, 18 with the audio filter descriptors of 16) and
/// later ones': `DrawIndices` is decoded only under those versions, checked before any of its bytes
/// are read. The stream itself carries no version.
const INDEXED_DRAWS: bool = true;

/// Render protocol 10 (NativeApi 22): `DrawIndices` of 32-bit indices.
const INDEX32_DRAWS: bool = true;

/// Property kinds in the stream.
mod kind {
    pub const FLOAT: u8 = 0;
    pub const VECTOR: u8 = 1;
    pub const TEXTURE: u8 = 2;
    pub const INT: u8 = 3;
    pub const MATRIX: u8 = 4;
    pub const BUFFER: u8 = 5;
    pub const ARRAY: u8 = 6;
    pub const IMAGE: u8 = 7;
    /// Render protocol 12: an array that later properties of the same stream reference by its
    /// id (`u32 id`, then as [`ARRAY`]); ids count from 0 in each stream.
    pub const SHARED_ARRAY: u8 = 8;
    /// Render protocol 12: the array [`SHARED_ARRAY`] defined earlier in this stream (`u32 id`).
    pub const ARRAY_REF: u8 = 9;
}

#[derive(Default)]
struct ReaderScratch {
    arrays: Vec<(u32, Arc<[f32]>)>,
    string_table: Vec<PropName>,
}

thread_local! {
    static READER_SCRATCH: RefCell<ReaderScratch> = RefCell::new(ReaderScratch::default());
}

/// Persistent session-scoped string table shared across command-stream flushes.
/// ID 0 is always `PropName::EMPTY`; subsequent IDs `1..N` are appended strictly monotonically
/// on the game thread whenever a flush defines new strings, and read lock-freely (shared `RwLock`
/// read guard) on steady-state frames from either the game thread or the render worker thread.
static SESSION_STRINGS: OnceLock<RwLock<Vec<PropName>>> = OnceLock::new();

fn session_strings() -> &'static RwLock<Vec<PropName>> {
    SESSION_STRINGS.get_or_init(|| RwLock::new(vec![PropName::EMPTY]))
}

/// Resets the persistent session string table back to `[PropName::EMPTY]` (called on session
/// startup/teardown after draining any queued async command streams).
pub fn reset_session_strings() {
    let mut table = session_strings().write().unwrap_or_else(|e| e.into_inner());
    table.clear();
    table.push(PropName::EMPTY);
}

enum StringStore {
    StreamLocal(Vec<PropName>),
    SessionRead(RwLockReadGuard<'static, Vec<PropName>>),
    SessionWrite(RwLockWriteGuard<'static, Vec<PropName>>),
}

impl StringStore {
    #[inline]
    fn get(&self, id: usize) -> Option<PropName> {
        match self {
            StringStore::StreamLocal(v) => v.get(id).copied(),
            StringStore::SessionRead(g) => g.get(id).copied(),
            StringStore::SessionWrite(g) => g.get(id).copied(),
        }
    }
}

fn define_into(table: &mut Vec<PropName>, id: u32, raw: &[u8]) -> Result<(), String> {
    if id as usize != table.len() {
        return Err(format!(
            "string {id} defined where {} was next",
            table.len()
        ));
    }
    let s = std::str::from_utf8(raw).map_err(|_| "a string is not UTF-8".to_string())?;
    table.push(PropName::intern(s));
    Ok(())
}

struct Reader<'a> {
    bytes: &'a [u8],
    at: usize,
    /// The stream's shared arrays, by id ([`kind::SHARED_ARRAY`]).
    arrays: Vec<(u32, Arc<[f32]>)>,
    /// The stream's interned names, either stream-local or backed by the persistent session table
    /// ([`op::DEFINE_STRING`]; id 0 is always `""`).
    strings: StringStore,
}

impl Drop for Reader<'_> {
    fn drop(&mut self) {
        self.arrays.clear();
        let arrays = std::mem::take(&mut self.arrays);
        let local_strings =
            match std::mem::replace(&mut self.strings, StringStore::StreamLocal(Vec::new())) {
                StringStore::StreamLocal(mut v) => {
                    v.clear();
                    Some(v)
                }
                StringStore::SessionRead(_) | StringStore::SessionWrite(_) => None,
            };
        let _ = READER_SCRATCH.try_with(|cell| {
            if let Ok(mut scratch) = cell.try_borrow_mut() {
                if arrays.capacity() <= 16_384 {
                    scratch.arrays = arrays;
                }
                if let Some(string_table) = local_strings
                    && string_table.capacity() <= 16_384
                {
                    scratch.string_table = string_table;
                }
            }
        });
    }
}

impl<'a> Reader<'a> {
    fn new(bytes: &'a [u8]) -> Self {
        let (arrays, mut string_table) = READER_SCRATCH
            .try_with(|cell| {
                if let Ok(mut scratch) = cell.try_borrow_mut() {
                    (
                        std::mem::take(&mut scratch.arrays),
                        std::mem::take(&mut scratch.string_table),
                    )
                } else {
                    (Vec::new(), Vec::new())
                }
            })
            .unwrap_or_default();
        // Stream-local id 0 is always the empty string.
        string_table.push(PropName::EMPTY);
        Self {
            bytes,
            at: 0,
            arrays,
            strings: StringStore::StreamLocal(string_table),
        }
    }

    fn new_session(bytes: &'a [u8], has_defines: bool) -> Self {
        let arrays = READER_SCRATCH
            .try_with(|cell| {
                if let Ok(mut scratch) = cell.try_borrow_mut() {
                    std::mem::take(&mut scratch.arrays)
                } else {
                    Vec::new()
                }
            })
            .unwrap_or_default();
        let strings = if has_defines {
            StringStore::SessionWrite(session_strings().write().unwrap_or_else(|e| e.into_inner()))
        } else {
            StringStore::SessionRead(session_strings().read().unwrap_or_else(|e| e.into_inner()))
        };
        Self {
            bytes,
            at: 0,
            arrays,
            strings,
        }
    }

    #[inline]
    fn take(&mut self, n: usize) -> Result<&'a [u8], String> {
        let end = self.at.checked_add(n).filter(|&e| e <= self.bytes.len());
        let Some(end) = end else {
            return Err(format!(
                "command stream ends inside a command at byte {}",
                self.at
            ));
        };
        let out = &self.bytes[self.at..end];
        self.at = end;
        Ok(out)
    }

    #[inline]
    fn u8(&mut self) -> Result<u8, String> {
        Ok(self.take(1)?[0])
    }

    #[inline]
    fn u32(&mut self) -> Result<u32, String> {
        let b = self.take(4)?;
        Ok(u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
    }

    #[inline]
    fn i32(&mut self) -> Result<i32, String> {
        Ok(self.u32()? as i32)
    }

    #[inline]
    fn u64(&mut self) -> Result<u64, String> {
        let b = self.take(8)?;
        Ok(u64::from_le_bytes([
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
        ]))
    }

    /// A target's depth, or a single target's color: plain, or [`NO_TEXTURE`] for none.
    #[inline]
    fn target_handle(&mut self, what: &str) -> Result<u64, String> {
        match self.u64()? {
            NO_TEXTURE => Ok(NO_TEXTURE),
            h => handle::plain(h, what),
        }
    }

    #[inline]
    fn f32(&mut self) -> Result<f32, String> {
        Ok(f32::from_bits(self.u32()?))
    }

    #[inline]
    fn floats<const N: usize>(&mut self) -> Result<[f32; N], String> {
        let bytes = self.take(N * 4)?;
        let mut out = [0.0f32; N];
        for (dst, chunk) in out.iter_mut().zip(bytes.chunks_exact(4)) {
            *dst = f32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]);
        }
        Ok(out)
    }

    fn define_string(&mut self) -> Result<(), String> {
        let id = self.u32()?;
        let n = self.u32()? as usize;
        let raw = self.take(n)?;
        match &mut self.strings {
            StringStore::StreamLocal(table) => define_into(table, id, raw),
            StringStore::SessionWrite(table) => define_into(table, id, raw),
            StringStore::SessionRead(_) => {
                // Upgrade read guard to write guard if an unexpected DEFINE_STRING arrives.
                self.strings = StringStore::StreamLocal(Vec::new());
                let mut table = session_strings().write().unwrap_or_else(|e| e.into_inner());
                let res = define_into(&mut table, id, raw);
                self.strings = StringStore::SessionWrite(table);
                res
            }
        }
    }

    #[inline]
    fn interned_string(&mut self) -> Result<PropName, String> {
        let id = self.u32()?;
        self.strings
            .get(id as usize)
            .ok_or_else(|| format!("string {id} is not defined in this stream"))
    }

    /// A texture handle used as itself (no element bits).
    #[inline]
    fn texture(&mut self, what: &str) -> Result<u64, String> {
        handle::plain(self.u64()?, what)
    }

    /// An array's components per element and its floats.
    fn array(&mut self) -> Result<(u32, Arc<[f32]>), String> {
        let components = self.u32()?;
        let n = self.u32()? as usize;
        let bytes = self.take(n.checked_mul(4).ok_or("an array's length overflows")?)?;
        let data = bytes
            .chunks_exact(4)
            .map(|b| f32::from_le_bytes([b[0], b[1], b[2], b[3]]))
            .collect();
        Ok((components, data))
    }

    /// A property; `sampled`: draw, global and compute texture bindings may name an element.
    #[inline]
    fn property(&mut self, sampled: bool) -> Result<(PropName, PropertyValue), String> {
        let name = self.interned_string()?;
        let value = match self.u8()? {
            kind::FLOAT => PropertyValue::Float(self.f32()?),
            kind::VECTOR => PropertyValue::Vector(self.floats()?),
            kind::TEXTURE => {
                let raw = self.u64()?;
                let handle = if sampled {
                    let elem = raw & handle::RESERVED;
                    if elem != handle::RESERVED && (elem == 0 || (raw & !handle::RESERVED) != 0) {
                        raw
                    } else {
                        let what = format!("texture property `{name}`");
                        handle::sampled(raw, &what)?
                    }
                } else if raw & handle::RESERVED == 0 {
                    raw
                } else {
                    let what = format!("texture property `{name}`");
                    handle::plain(raw, &what)?
                };
                PropertyValue::Texture {
                    handle,
                    st: self.floats()?,
                }
            }
            kind::INT => PropertyValue::Int(self.i32()?),
            kind::MATRIX => PropertyValue::Matrix(self.floats()?),
            kind::BUFFER => PropertyValue::Buffer(self.u64()?),
            kind::ARRAY => {
                let (components, data) = self.array()?;
                PropertyValue::Array { components, data }
            }
            kind::SHARED_ARRAY => {
                let id = self.u32()?;
                if id as usize != self.arrays.len() {
                    return Err(format!(
                        "shared array {id} defined where {} was next",
                        self.arrays.len()
                    ));
                }
                let (components, data) = self.array()?;
                self.arrays.push((components, data.clone()));
                PropertyValue::Array { components, data }
            }
            kind::ARRAY_REF => {
                let id = self.u32()?;
                let Some((components, data)) = self.arrays.get(id as usize) else {
                    return Err(format!("shared array {id} is not defined in this stream"));
                };
                PropertyValue::Array {
                    components: *components,
                    data: data.clone(),
                }
            }
            kind::IMAGE => PropertyValue::Image {
                handle: handle::plain(self.u64()?, "an image property")?,
                mip: self.i32()?,
            },
            k => return Err(format!("unknown property kind {k}")),
        };
        Ok((name, value))
    }
}

/// Decodes a self-contained stream into a pooled [`CommandBatch`]; an unknown opcode or a
/// truncated command is an error.
pub fn parse(bytes: &[u8]) -> Result<CommandBatch, String> {
    parse_reader(Reader::new(bytes))
}

/// Decodes a stream backed by the persistent session string table (`SESSION_STRINGS`).
/// When `has_defines` is `false`, takes a shared read lock (zero writer contention on steady-state
/// frames); when `true`, takes a write lock to append new [`op::DEFINE_STRING`] definitions.
pub fn parse_session(bytes: &[u8], has_defines: bool) -> Result<CommandBatch, String> {
    parse_reader(Reader::new_session(bytes, has_defines))
}

fn parse_reader(mut r: Reader<'_>) -> Result<CommandBatch, String> {
    let bytes = r.bytes;
    let mut out = CommandBatch::acquire();
    let mut last_draw_props: Option<ArenaRange> = None;
    while r.at < bytes.len() {
        let opcode = r.u8()?;
        if opcode == op::DEFINE_STRING {
            r.define_string()?;
            continue;
        }
        let command = match opcode {
            op::BEGIN_FRAME => Command::BeginFrame {
                screen_width: r.i32()?,
                screen_height: r.i32()?,
                color_space: r.i32()?,
                fixed_game_view: r.i32()? != 0,
            },
            op::END_FRAME => Command::EndFrame,
            op::SET_TARGET => Command::SetTarget {
                color: r.target_handle("SetTarget color")?,
                depth: r.target_handle("a target's depth")?,
                mip: r.i32()?,
                slice: r.i32()?,
                extra: ArenaRange::EMPTY,
            },
            op::SET_TARGETS => {
                let count = r.u32()? as usize;
                if count == 0 || count > 8 {
                    return Err(format!("SetTargets with {count} colors"));
                }
                let color = r.texture("SetTargets color")?;
                let extra_start = out.targets.len() as u32;
                for _ in 1..count {
                    out.targets.push(r.texture("SetTargets color")?);
                }
                let extra = ArenaRange {
                    start: extra_start,
                    len: (count - 1) as u32,
                };
                let depth = r.target_handle("a target's depth")?;
                let mip = r.i32()?;
                let slice = r.i32()?;
                Command::SetTarget {
                    color,
                    depth,
                    mip,
                    slice,
                    extra,
                }
            }
            op::MESH_INSTANCE => Command::MeshInstance {
                index: r.u32()?,
                count: r.u32()?,
            },
            op::INSTANCE_MULTIPLIER => Command::InstanceMultiplier(r.u32()?),
            op::SCREEN_STAND_IN => Command::ScreenStandIn(r.u64()?),
            op::DOTS_DRAW => {
                let mut header = [0u32; DOTS_HEADER_WORDS];
                for word in &mut header {
                    *word = r.u32()?;
                }
                let window_offset = r.u32()?;
                let window_size = r.u32()?;
                let indirect = r.u32()?;
                let count = r.u32()? as usize;
                let vis_bytes =
                    r.take(count.checked_mul(4).ok_or("DotsDraw visible overflows")?)?;
                let start = out.visible.len() as u32;
                out.visible.reserve(count);
                for chunk in vis_bytes.chunks_exact(4) {
                    out.visible
                        .push(u32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]));
                }
                Command::DotsDraw(DotsDraw {
                    header,
                    window_offset,
                    window_size,
                    indirect,
                    visible: ArenaRange {
                        start,
                        len: count as u32,
                    },
                })
            }
            op::DRAW_SETUP => Command::DrawSetup {
                instances: r.u32()?,
                args: r.u64()?,
                offset: r.u32()?,
                indexed: r.u8()? != 0,
            },
            op::DRAW_SHAPE => {
                let topology = r.u8()?;
                let base_vertex = r.i32()?;
                let count = r.u32()?;
                if !matches!(
                    topology,
                    DRAW_SHAPE_TRIANGLES
                        | DRAW_SHAPE_LINES
                        | DRAW_SHAPE_LINE_STRIP
                        | DRAW_SHAPE_POINTS
                        | DRAW_SHAPE_MESH_TOPOLOGY
                ) {
                    return Err(format!("DrawShape of topology {topology}"));
                }
                Command::DrawShape {
                    topology,
                    base_vertex,
                    count,
                }
            }
            op::INSTANCED_BATCH => {
                let count = r.u32()?;
                let flags = r.u8()?;
                if count == 0 {
                    return Err("InstancedBatch with zero count".into());
                }
                if flags
                    & !(INSTANCED_BATCH_HAS_LIGHTMAP_ST
                        | INSTANCED_BATCH_HAS_LOD_FADE
                        | INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA
                        | INSTANCED_BATCH_STILL_MOTION)
                    != 0
                {
                    return Err(format!("InstancedBatch with unknown flags {flags:#x}"));
                }
                let float_count = InstancedBatch::float_count(count as usize, flags)
                    .ok_or("InstancedBatch float count overflows")?;
                let byte_len = float_count
                    .checked_mul(4)
                    .ok_or("InstancedBatch byte length overflows")?;
                let raw = r.take(byte_len)?;
                let start = out.floats.len() as u32;
                out.floats.reserve(float_count);
                for chunk in raw.chunks_exact(4) {
                    out.floats
                        .push(f32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]));
                }
                Command::InstancedBatch(InstancedBatch {
                    count,
                    flags,
                    floats: ArenaRange {
                        start,
                        len: float_count as u32,
                    },
                })
            }
            op::DRAW_INDEX_RANGE => Command::DrawIndexRange {
                first_index: r.u32()?,
                index_count: r.u32()?,
                base_vertex: r.i32()?,
            },
            op::SRP_BATCHING => Command::SrpBatching(r.u8()? != 0),
            op::VIEWPORT_TAG => Command::ViewportTag(r.u8()? != 0),
            op::DRAW_INDICES if INDEXED_DRAWS => {
                let buffer = r.u64()?;
                let size = r.u8()?;
                let first = r.u32()?;
                let count = r.u32()?;
                if buffer == 0 {
                    return Err("DrawIndices without a buffer".into());
                }
                if size != DRAW_INDEX_SIZE && !(INDEX32_DRAWS && size == DRAW_INDEX32_SIZE) {
                    return Err(format!("DrawIndices of {size}-byte indices"));
                }
                if count == 0 || first.checked_add(count).is_none() {
                    return Err(format!("DrawIndices of {count} indices from {first}"));
                }
                Command::DrawIndices {
                    buffer,
                    size,
                    first,
                    count,
                }
            }
            op::CLEAR => Command::Clear {
                flags: r.u8()?,
                color: r.floats()?,
                depth: r.f32()?,
                stencil: r.u32()?,
            },
            op::VIEWPORT => Command::Viewport(r.floats()?),
            op::CAMERA => {
                let view = r.floats()?;
                let projection = r.floats()?;
                let flags = r.u32()?;
                let clip_planes = if flags & camera::CLIP_PLANES != 0 {
                    Some(r.floats()?)
                } else {
                    None
                };
                Command::Camera {
                    view,
                    projection,
                    flags,
                    clip_planes,
                }
            }
            op::GLOBAL => {
                let (name, value) = r.property(true)?;
                Command::Global(name, value)
            }
            op::KEYWORD => Command::Keyword(r.interned_string()?, r.u8()? != 0),
            op::RENDER_PIPELINE => Command::RenderPipeline(r.interned_string()?),
            op::PASS_TAGS => {
                let count = r.u32()? as usize;
                let start = out.names.len() as u32;
                let max_possible = (bytes.len() - r.at) / 4;
                out.names.reserve(count.min(max_possible));
                for _ in 0..count {
                    out.names.push(r.interned_string()?);
                }
                Command::PassTags(ArenaRange {
                    start,
                    len: count as u32,
                })
            }
            op::COLOR_SPACE => Command::ColorSpace(r.i32()?),
            op::ANISOTROPY => Command::Anisotropy {
                mode: r.i32()?,
                forced_min: r.i32()?,
                global_max: r.i32()?,
            },
            op::MIPMAP_LIMIT => Command::MipmapLimit(r.i32()?),
            op::SHADOW_SAMPLING_MODE => {
                let texture = r.texture("SetShadowSamplingMode")?;
                let compare = r.u8()? != 0;
                let filter = match r.u8()? as i8 {
                    -1 => None,
                    f @ 0..=2 => Some(i32::from(f)),
                    other => {
                        return Err(format!(
                            "SetShadowSamplingMode: invalid filter mode byte {other}"
                        ));
                    }
                };
                Command::SetShadowSamplingMode {
                    texture,
                    compare,
                    filter,
                }
            }
            op::DEFAULT_RENDERING_LAYER => Command::DefaultRenderingLayer(r.u32()?),
            op::SIGNAL_FENCE => Command::SignalFence(r.u64()?),
            op::DEPTH_BIAS => Command::DepthBias {
                bias: r.f32()?,
                slope: r.f32()?,
            },
            op::STATE_OVERRIDE => Command::StateOverride(if r.u8()? == 0 {
                None
            } else {
                let mask = r.u32()?;
                let mut blend = [0u8; 7];
                blend.copy_from_slice(r.take(7)?);
                let cull = r.u8()?;
                let offset_units = r.i32()?;
                let offset_factor = r.f32()?;
                let conservative = r.u8()? != 0;
                let zwrite = r.u8()? != 0;
                let ztest = r.u8()?;
                let stencil_enabled = r.u8()? != 0;
                let stencil_ref = r.u8()?;
                let stencil_read_mask = r.u8()?;
                let stencil_write_mask = r.u8()?;
                let mut stencil = [0u8; 8];
                stencil.copy_from_slice(r.take(8)?);
                Some(StateOverride {
                    mask,
                    blend,
                    cull,
                    offset_units,
                    offset_factor,
                    conservative,
                    zwrite,
                    ztest,
                    stencil_enabled,
                    stencil_ref,
                    stencil_read_mask,
                    stencil_write_mask,
                    stencil,
                })
            }),
            op::DRAW => {
                let mesh = r.u64()?;
                let submesh = r.i32()?;
                let material = r.u64()?;
                let pass = r.i32()?;
                let model = r.floats()?;
                let color = r.floats()?;
                let main_texture = r.texture("a draw's main texture")?;
                let draw_flags = r.u8()?;
                let clip: [f32; 4] = r.floats()?;
                let properties = if draw_flags & DRAW_FLAG_REUSE_PROPERTIES != 0 {
                    last_draw_props
                        .ok_or("Draw with REUSE_PROPERTIES before any prior draw in this stream")?
                } else {
                    let count = r.u32()? as usize;
                    let prop_start = out.properties.len() as u32;
                    // Each property is at least 9 bytes (4B string id + 1B kind + 4B payload).
                    let max_possible = (bytes.len() - r.at) / 9;
                    out.properties.reserve(count.min(max_possible));
                    for _ in 0..count {
                        out.properties.push(r.property(true)?);
                    }
                    let range = ArenaRange {
                        start: prop_start,
                        len: count as u32,
                    };
                    last_draw_props = Some(range);
                    range
                };
                Command::Draw(Draw {
                    mesh,
                    submesh,
                    material,
                    pass,
                    model,
                    color,
                    main_texture,
                    clip: (draw_flags & 1 != 0).then_some(clip),
                    raw_winding: draw_flags & 2 != 0,
                    flip_winding: draw_flags & 4 != 0,
                    tint: DrawTint::from_flags(draw_flags),
                    properties,
                })
            }
            op::MESH_BUFFERS => {
                let mesh = r.u64()?;
                let source_slot = r.u8()?;
                if source_slot > 3 {
                    return Err("invalid mesh GPU source slot".into());
                }
                let vertex_mask = r.u32()?;
                let vertices = r.u32()?;
                let mut streams = [(0, 0); 4];
                for stream in &mut streams {
                    *stream = (r.u64()?, r.u32()?);
                }
                let count = r.u32()?;
                if count > 14 {
                    return Err("too many mesh attributes".into());
                }
                let mut attributes = Vec::with_capacity(count as usize);
                for _ in 0..count {
                    let d = [r.u32()?, r.u32()?, r.u32()?, r.u32()?];
                    if d[0] > 13 || d[1] > 11 || !(1..=4).contains(&d[2]) || d[3] > 3 {
                        return Err("invalid mesh GPU layout".into());
                    }
                    attributes.push(d);
                }
                let indices = r.u64()?;
                let index_size = r.u32()?;
                if ![2, 4].contains(&index_size) {
                    return Err("invalid mesh index size".into());
                }
                let index_count = r.u32()?;
                let count = r.u32()? as usize;
                let mut submeshes = Vec::with_capacity(count.min((bytes.len() - r.at) / 12));
                for _ in 0..count {
                    submeshes.push([r.u32()?, r.u32()?, r.u32()?]);
                }
                Command::MeshBuffers(Box::new(MeshBuffers {
                    mesh,
                    source_slot,
                    vertex_mask,
                    vertices,
                    streams,
                    attributes,
                    indices,
                    index_size,
                    index_count,
                    submeshes,
                }))
            }
            op::CREATE_BUFFER => Command::CreateBuffer {
                handle: r.u64()?,
                size: r.u64()?,
                usage: r.u32()?,
            },
            op::BUFFER_DATA => {
                let handle = r.u64()?;
                let offset = r.u64()?;
                let n = r.u32()? as usize;
                let slice = r.take(n)?;
                let start = out.bytes.len() as u32;
                out.bytes.extend_from_slice(slice);
                Command::BufferData {
                    handle,
                    offset,
                    data: ArenaRange {
                        start,
                        len: n as u32,
                    },
                }
            }
            op::RELEASE_BUFFER => Command::ReleaseBuffer(r.u64()?),
            op::COPY_BUFFER => Command::CopyBuffer {
                source: r.u64()?,
                source_offset: r.u64()?,
                destination: r.u64()?,
                destination_offset: r.u64()?,
                size: r.u64()?,
            },
            op::SET_COUNTER => Command::SetCounter {
                buffer: r.u64()?,
                value: r.u32()?,
            },
            op::COPY_COUNTER => Command::CopyCounter {
                source: r.u64()?,
                destination: r.u64()?,
                offset: r.u32()?,
            },
            op::DISPATCH | op::DISPATCH_INDIRECT => {
                let indirect = if opcode == op::DISPATCH_INDIRECT {
                    Some((r.u64()?, r.u32()?))
                } else {
                    None
                };
                let file = r.interned_string()?;
                let kernel = r.interned_string()?;
                let kw_count = r.u32()? as usize;
                let kw_start = out.names.len() as u32;
                let max_kw = (bytes.len() - r.at) / 4;
                out.names.reserve(kw_count.min(max_kw));
                for _ in 0..kw_count {
                    out.names.push(r.interned_string()?);
                }
                let groups = [r.u32()?, r.u32()?, r.u32()?];
                let count = r.u32()? as usize;
                let prop_start = out.properties.len() as u32;
                let max_props = (bytes.len() - r.at) / 9;
                out.properties.reserve(count.min(max_props));
                for _ in 0..count {
                    out.properties.push(r.property(true)?);
                }
                Command::Dispatch(Dispatch {
                    file,
                    kernel,
                    keywords: ArenaRange {
                        start: kw_start,
                        len: kw_count as u32,
                    },
                    groups,
                    indirect,
                    properties: ArenaRange {
                        start: prop_start,
                        len: count as u32,
                    },
                })
            }
            op::RESOLVE_TEXTURE => Command::ResolveTexture {
                texture: r.texture("ResolveTexture")?,
                destination: r.texture("ResolveTexture destination")?,
            },
            op::RESOLVE_FRAMEBUFFER => {
                let source = r.texture("ResolveFramebuffer source")?;
                let destination = r.texture("ResolveFramebuffer destination")?;
                let flags = r.u8()?;
                Command::ResolveFramebuffer {
                    source,
                    destination,
                    retained: flags & 1 != 0,
                    screen_camera: flags & 2 != 0,
                    screen_rect: if flags & 4 != 0 {
                        Some([r.i32()?, r.i32()?, r.i32()?, r.i32()?])
                    } else {
                        None
                    },
                }
            }
            op::PLUGIN => {
                let kind = r.u8()?;
                let callback = r.u64()?;
                Command::Plugin(match kind {
                    plugin_kind::EVENT => PluginCall::Event {
                        callback,
                        id: r.i32()?,
                    },
                    plugin_kind::EVENT_AND_DATA => PluginCall::EventAndData {
                        callback,
                        id: r.i32()?,
                        data: r.u64()?,
                    },
                    plugin_kind::TEXTURE_UPDATE_V1 | plugin_kind::TEXTURE_UPDATE_V2 => {
                        PluginCall::TextureUpdate {
                            callback,
                            texture: r.texture("plugin texture update")?,
                            user_data: r.u32()?,
                            v2: kind == plugin_kind::TEXTURE_UPDATE_V2,
                            format: r.u32()?,
                            bytes_per_pixel: r.u32()?,
                        }
                    }
                    plugin_kind::CUSTOM_BLIT => PluginCall::CustomBlit {
                        callback,
                        command: r.u32()?,
                        source: r.u32()?,
                        destination: r.u64()?,
                        param: r.u32()?,
                        flags: r.u32()?,
                    },
                    k => return Err(format!("unknown plugin call kind {k}")),
                })
            }
            op::GENERATE_MIPS => Command::GenerateMips {
                texture: r.texture("GenerateMips")?,
            },
            op::COPY_TEXTURE => Command::CopyTexture {
                source: r.texture("CopyTexture source")?,
                source_slice: r.i32()?,
                source_mip: r.i32()?,
                source_rect: [r.i32()?, r.i32()?, r.i32()?, r.i32()?],
                destination: r.texture("CopyTexture destination")?,
                destination_slice: r.i32()?,
                destination_mip: r.i32()?,
                destination_x: r.i32()?,
                destination_y: r.i32()?,
            },
            op::COPY_DEPTH => Command::CopyDepth {
                source: r.texture("CopyDepth source")?,
                destination: r.texture("CopyDepth destination")?,
            },
            op::COPY_TEXTURE_ALPHA => Command::CopyTextureAlpha {
                source: r.texture("CopyTextureAlpha source")?,
                destination: r.texture("CopyTextureAlpha destination")?,
                destination_slice: r.i32()?,
            },
            op::DESATURATE_TARGET => Command::DesaturateTarget {
                target: r.texture("DesaturateTarget target")?,
                saturation: r.f32()?,
                brightness: r.f32()?,
                tint: [r.f32()?, r.f32()?, r.f32()?, r.f32()?],
            },
            op::PUBLISH_EDITOR_PREVIEW => {
                let handle = r.u64()?;
                let flags = r.u8()?;
                Command::PublishEditorPreview {
                    handle,
                    is_render_target: (flags & 1) != 0,
                    is_thumbnail: (flags & 2) != 0,
                }
            }
            op::SELECTION_OUTLINE => Command::SelectionOutline {
                target: r.texture("SelectionOutline target")?,
                mask: r.texture("SelectionOutline mask")?,
                primary_color: [r.f32()?, r.f32()?, r.f32()?, r.f32()?],
                child_color: [r.f32()?, r.f32()?, r.f32()?, r.f32()?],
                thickness: r.f32()?,
            },
            other => return Err(format!("unknown command {other} at byte {}", r.at - 1)),
        };
        out.commands.push(command);
    }
    Ok(out)
}

/// Encodes commands as the managed engine does (for native producers and tests).
#[derive(Default)]
pub struct Writer {
    pub bytes: Vec<u8>,
    string_table: rustc_hash::FxHashMap<PropName, u32>,
}

impl Writer {
    fn u32(&mut self, v: u32) {
        self.bytes.extend_from_slice(&v.to_le_bytes());
    }

    fn u64(&mut self, v: u64) {
        self.bytes.extend_from_slice(&v.to_le_bytes());
    }

    fn floats(&mut self, v: &[f32]) {
        for f in v {
            self.u32(f.to_bits());
        }
    }

    /// Ensures `name` has a stream-local ID, emitting [`op::DEFINE_STRING`] on first use.
    /// Empty string is always built-in ID 0. Must be called before starting any command that
    /// references the returned ID.
    fn intern(&mut self, name: PropName) -> u32 {
        if name == PropName::EMPTY {
            return 0;
        }
        if let Some(&id) = self.string_table.get(&name) {
            return id;
        }
        let id = self.string_table.len() as u32 + 1;
        self.string_table.insert(name, id);
        let s = name.as_str();
        self.bytes.push(op::DEFINE_STRING);
        self.u32(id);
        self.u32(s.len() as u32);
        self.bytes.extend_from_slice(s.as_bytes());
        id
    }

    fn write_property_body(&mut self, id: u32, value: &PropertyValue) {
        self.u32(id);
        match value {
            PropertyValue::Float(f) => {
                self.bytes.push(kind::FLOAT);
                self.floats(&[*f]);
            }
            PropertyValue::Vector(v) => {
                self.bytes.push(kind::VECTOR);
                self.floats(v);
            }
            PropertyValue::Texture { handle, st } => {
                self.bytes.push(kind::TEXTURE);
                self.u64(*handle);
                self.floats(st);
            }
            PropertyValue::Int(i) => {
                self.bytes.push(kind::INT);
                self.u32(*i as u32);
            }
            PropertyValue::Matrix(m) => {
                self.bytes.push(kind::MATRIX);
                self.floats(m);
            }
            PropertyValue::Buffer(handle) => {
                self.bytes.push(kind::BUFFER);
                self.u64(*handle);
            }
            PropertyValue::Array { components, data } => {
                self.bytes.push(kind::ARRAY);
                self.u32(*components);
                self.u32(data.len() as u32);
                self.floats(data);
            }
            PropertyValue::Image { handle, mip } => {
                self.bytes.push(kind::IMAGE);
                self.u64(*handle);
                self.u32(*mip as u32);
            }
        }
    }

    /// Encodes every command in `batch`.
    pub fn write_batch(&mut self, batch: &CommandBatch) {
        for command in batch.commands() {
            self.write_in(command, batch);
        }
    }

    /// Encodes a standalone command that carries no non-empty [`ArenaRange`] payloads.
    pub fn write(&mut self, command: &Command) {
        let empty = CommandBatch::new();
        self.write_in(command, &empty);
    }

    /// Encodes `command`, resolving its [`ArenaRange`] payloads from `batch`.
    pub fn write_in(&mut self, command: &Command, batch: &CommandBatch) {
        match command {
            Command::BeginFrame {
                screen_width,
                screen_height,
                color_space,
                fixed_game_view,
            } => {
                self.bytes.push(op::BEGIN_FRAME);
                self.u32(*screen_width as u32);
                self.u32(*screen_height as u32);
                self.u32(*color_space as u32);
                self.u32(u32::from(*fixed_game_view));
            }
            Command::EndFrame => self.bytes.push(op::END_FRAME),
            Command::SetTarget {
                color,
                depth,
                mip,
                slice,
                extra,
            } => {
                let extra = batch.targets(*extra);
                if extra.is_empty() {
                    self.bytes.push(op::SET_TARGET);
                } else {
                    self.bytes.push(op::SET_TARGETS);
                    self.u32(1 + extra.len() as u32);
                }
                self.u64(*color);
                for e in extra {
                    self.u64(*e);
                }
                self.u64(*depth);
                self.u32(*mip as u32);
                self.u32(*slice as u32);
            }
            Command::InstanceMultiplier(multiplier) => {
                self.bytes.push(op::INSTANCE_MULTIPLIER);
                self.u32(*multiplier);
            }
            Command::ScreenStandIn(texture) => {
                self.bytes.push(op::SCREEN_STAND_IN);
                self.u64(*texture);
            }
            Command::DotsDraw(d) => {
                let visible = batch.visible(d.visible);
                self.bytes.push(op::DOTS_DRAW);
                for word in d.header {
                    self.u32(word);
                }
                self.u32(d.window_offset);
                self.u32(d.window_size);
                self.u32(d.indirect);
                self.u32(visible.len() as u32);
                for v in visible {
                    self.u32(*v);
                }
            }
            Command::MeshInstance { index, count } => {
                self.bytes.push(op::MESH_INSTANCE);
                self.u32(*index);
                self.u32(*count);
            }
            Command::DrawSetup {
                instances,
                args,
                offset,
                indexed,
            } => {
                self.bytes.push(op::DRAW_SETUP);
                self.u32(*instances);
                self.u64(*args);
                self.u32(*offset);
                self.bytes.push(*indexed as u8);
            }
            Command::DrawShape {
                topology,
                base_vertex,
                count,
            } => {
                self.bytes.push(op::DRAW_SHAPE);
                self.bytes.push(*topology);
                self.u32(*base_vertex as u32);
                self.u32(*count);
            }
            Command::InstancedBatch(b) => {
                let floats = batch.floats(b.floats);
                self.bytes.push(op::INSTANCED_BATCH);
                self.u32(b.count);
                self.bytes.push(b.flags);
                self.floats(floats);
            }
            Command::DrawIndexRange {
                first_index,
                index_count,
                base_vertex,
            } => {
                self.bytes.push(op::DRAW_INDEX_RANGE);
                self.u32(*first_index);
                self.u32(*index_count);
                self.u32(*base_vertex as u32);
            }
            Command::SrpBatching(enabled) => {
                self.bytes.push(op::SRP_BATCHING);
                self.bytes.push(*enabled as u8);
            }
            Command::ViewportTag(is_scene_view) => {
                self.bytes.push(op::VIEWPORT_TAG);
                self.bytes.push(*is_scene_view as u8);
            }
            Command::DrawIndices {
                buffer,
                size,
                first,
                count,
            } => {
                self.bytes.push(op::DRAW_INDICES);
                self.u64(*buffer);
                self.bytes.push(*size);
                self.u32(*first);
                self.u32(*count);
            }
            Command::Clear {
                flags,
                color,
                depth,
                stencil,
            } => {
                self.bytes.push(op::CLEAR);
                self.bytes.push(*flags);
                self.floats(color);
                self.floats(&[*depth]);
                self.u32(*stencil);
            }
            Command::Viewport(v) => {
                self.bytes.push(op::VIEWPORT);
                self.floats(v);
            }
            Command::Camera {
                view,
                projection,
                flags,
                clip_planes,
            } => {
                self.bytes.push(op::CAMERA);
                self.floats(view);
                self.floats(projection);
                let flags = if clip_planes.is_some() {
                    *flags | camera::CLIP_PLANES
                } else {
                    *flags & !camera::CLIP_PLANES
                };
                self.u32(flags);
                if let Some(planes) = clip_planes {
                    self.floats(planes);
                }
            }
            Command::Global(name, value) => {
                let id = self.intern(*name);
                self.bytes.push(op::GLOBAL);
                self.write_property_body(id, value);
            }
            Command::Keyword(name, on) => {
                let id = self.intern(*name);
                self.bytes.push(op::KEYWORD);
                self.u32(id);
                self.bytes.push(*on as u8);
            }
            Command::RenderPipeline(tag) => {
                let id = self.intern(*tag);
                self.bytes.push(op::RENDER_PIPELINE);
                self.u32(id);
            }
            Command::PassTags(range) => {
                let tags = batch.names(*range);
                let ids: Vec<u32> = tags.iter().map(|&tag| self.intern(tag)).collect();
                self.bytes.push(op::PASS_TAGS);
                self.u32(ids.len() as u32);
                for id in ids {
                    self.u32(id);
                }
            }
            Command::DepthBias { bias, slope } => {
                self.bytes.push(op::DEPTH_BIAS);
                self.floats(&[*bias, *slope]);
            }
            Command::Anisotropy {
                mode,
                forced_min,
                global_max,
            } => {
                self.bytes.push(op::ANISOTROPY);
                for v in [mode, forced_min, global_max] {
                    self.bytes.extend_from_slice(&v.to_le_bytes());
                }
            }
            Command::ColorSpace(space) => {
                self.bytes.push(op::COLOR_SPACE);
                self.bytes.extend_from_slice(&space.to_le_bytes());
            }
            Command::MipmapLimit(limit) => {
                self.bytes.push(op::MIPMAP_LIMIT);
                self.bytes.extend_from_slice(&limit.to_le_bytes());
            }
            Command::SetShadowSamplingMode {
                texture,
                compare,
                filter,
            } => {
                self.bytes.push(op::SHADOW_SAMPLING_MODE);
                self.bytes.extend_from_slice(&texture.to_le_bytes());
                self.bytes.push(u8::from(*compare));
                let filter_byte: i8 = match filter {
                    None => -1,
                    Some(f) => *f as i8,
                };
                self.bytes.push(filter_byte as u8);
            }
            Command::DefaultRenderingLayer(bits) => {
                self.bytes.push(op::DEFAULT_RENDERING_LAYER);
                self.u32(*bits);
            }
            Command::SignalFence(sequence) => {
                self.bytes.push(op::SIGNAL_FENCE);
                self.bytes.extend_from_slice(&sequence.to_le_bytes());
            }
            Command::StateOverride(None) => self.bytes.extend_from_slice(&[op::STATE_OVERRIDE, 0]),
            Command::StateOverride(Some(s)) => {
                self.bytes.extend_from_slice(&[op::STATE_OVERRIDE, 1]);
                self.u32(s.mask);
                self.bytes.extend_from_slice(&s.blend);
                self.bytes.push(s.cull);
                self.u32(s.offset_units as u32);
                self.floats(&[s.offset_factor]);
                self.bytes.extend_from_slice(&[
                    s.conservative as u8,
                    s.zwrite as u8,
                    s.ztest,
                    s.stencil_enabled as u8,
                    s.stencil_ref,
                    s.stencil_read_mask,
                    s.stencil_write_mask,
                ]);
                self.bytes.extend_from_slice(&s.stencil);
            }
            Command::MeshBuffers(m) => {
                self.bytes.push(op::MESH_BUFFERS);
                self.u64(m.mesh);
                self.bytes.push(m.source_slot);
                self.u32(m.vertex_mask);
                self.u32(m.vertices);
                for (handle, stride) in m.streams {
                    self.u64(handle);
                    self.u32(stride);
                }
                self.u32(m.attributes.len() as u32);
                for d in &m.attributes {
                    for n in d {
                        self.u32(*n);
                    }
                }
                self.u64(m.indices);
                self.u32(m.index_size);
                self.u32(m.index_count);
                self.u32(m.submeshes.len() as u32);
                for sub in &m.submeshes {
                    for n in sub {
                        self.u32(*n);
                    }
                }
            }
            Command::CreateBuffer {
                handle,
                size,
                usage,
            } => {
                self.bytes.push(op::CREATE_BUFFER);
                self.u64(*handle);
                self.u64(*size);
                self.u32(*usage);
            }
            Command::BufferData {
                handle,
                offset,
                data,
            } => {
                let data = batch.bytes(*data);
                self.bytes.push(op::BUFFER_DATA);
                self.u64(*handle);
                self.u64(*offset);
                self.u32(data.len() as u32);
                self.bytes.extend_from_slice(data);
            }
            Command::ReleaseBuffer(handle) => {
                self.bytes.push(op::RELEASE_BUFFER);
                self.u64(*handle);
            }
            Command::CopyBuffer {
                source,
                source_offset,
                destination,
                destination_offset,
                size,
            } => {
                self.bytes.push(op::COPY_BUFFER);
                for v in [source, source_offset, destination, destination_offset, size] {
                    self.u64(*v);
                }
            }
            Command::SetCounter { buffer, value } => {
                self.bytes.push(op::SET_COUNTER);
                self.u64(*buffer);
                self.u32(*value);
            }
            Command::CopyCounter {
                source,
                destination,
                offset,
            } => {
                self.bytes.push(op::COPY_COUNTER);
                self.u64(*source);
                self.u64(*destination);
                self.u32(*offset);
            }
            Command::Dispatch(d) => {
                let file_id = self.intern(d.file);
                let kernel_id = self.intern(d.kernel);
                let keywords = batch.names(d.keywords);
                let kw_ids: Vec<u32> = keywords.iter().map(|&k| self.intern(k)).collect();
                let props = batch.properties(d.properties);
                let prop_ids: Vec<u32> = props.iter().map(|(name, _)| self.intern(*name)).collect();
                match d.indirect {
                    Some((args, offset)) => {
                        self.bytes.push(op::DISPATCH_INDIRECT);
                        self.u64(args);
                        self.u32(offset);
                    }
                    None => self.bytes.push(op::DISPATCH),
                }
                self.u32(file_id);
                self.u32(kernel_id);
                self.u32(kw_ids.len() as u32);
                for id in kw_ids {
                    self.u32(id);
                }
                for g in d.groups {
                    self.u32(g);
                }
                self.u32(props.len() as u32);
                for (id, (_, value)) in prop_ids.into_iter().zip(props) {
                    self.write_property_body(id, value);
                }
            }
            Command::ResolveTexture {
                texture,
                destination,
            } => {
                self.bytes.push(op::RESOLVE_TEXTURE);
                self.u64(*texture);
                self.u64(*destination);
            }
            Command::ResolveFramebuffer {
                source,
                destination,
                retained,
                screen_camera,
                screen_rect,
            } => {
                self.bytes.push(op::RESOLVE_FRAMEBUFFER);
                self.u64(*source);
                self.u64(*destination);
                self.bytes.push(
                    u8::from(*retained)
                        | (u8::from(*screen_camera) << 1)
                        | (u8::from(screen_rect.is_some()) << 2),
                );
                if let Some(rect) = screen_rect {
                    for coordinate in rect {
                        self.u32(*coordinate as u32);
                    }
                }
            }
            Command::GenerateMips { texture } => {
                self.bytes.push(op::GENERATE_MIPS);
                self.u64(*texture);
            }
            Command::Plugin(call) => {
                self.bytes.push(op::PLUGIN);
                match call {
                    PluginCall::Event { callback, id } => {
                        self.bytes.push(plugin_kind::EVENT);
                        self.u64(*callback);
                        self.u32(*id as u32);
                    }
                    PluginCall::EventAndData { callback, id, data } => {
                        self.bytes.push(plugin_kind::EVENT_AND_DATA);
                        self.u64(*callback);
                        self.u32(*id as u32);
                        self.u64(*data);
                    }
                    PluginCall::TextureUpdate {
                        callback,
                        texture,
                        user_data,
                        v2,
                        format,
                        bytes_per_pixel,
                    } => {
                        self.bytes.push(if *v2 {
                            plugin_kind::TEXTURE_UPDATE_V2
                        } else {
                            plugin_kind::TEXTURE_UPDATE_V1
                        });
                        self.u64(*callback);
                        self.u64(*texture);
                        for v in [*user_data, *format, *bytes_per_pixel] {
                            self.u32(v);
                        }
                    }
                    PluginCall::CustomBlit {
                        callback,
                        command,
                        source,
                        destination,
                        param,
                        flags,
                    } => {
                        self.bytes.push(plugin_kind::CUSTOM_BLIT);
                        self.u64(*callback);
                        self.u32(*command);
                        self.u32(*source);
                        self.u64(*destination);
                        self.u32(*param);
                        self.u32(*flags);
                    }
                }
            }
            Command::CopyTexture {
                source,
                source_slice,
                source_mip,
                source_rect,
                destination,
                destination_slice,
                destination_mip,
                destination_x,
                destination_y,
            } => {
                self.bytes.push(op::COPY_TEXTURE);
                self.u64(*source);
                self.u32(*source_slice as u32);
                self.u32(*source_mip as u32);
                for v in source_rect {
                    self.u32(*v as u32);
                }
                self.u64(*destination);
                self.u32(*destination_slice as u32);
                self.u32(*destination_mip as u32);
                self.u32(*destination_x as u32);
                self.u32(*destination_y as u32);
            }
            Command::CopyDepth {
                source,
                destination,
            } => {
                self.bytes.push(op::COPY_DEPTH);
                self.u64(*source);
                self.u64(*destination);
            }
            Command::CopyTextureAlpha {
                source,
                destination,
                destination_slice,
            } => {
                self.bytes.push(op::COPY_TEXTURE_ALPHA);
                self.u64(*source);
                self.u64(*destination);
                self.u32(*destination_slice as u32);
            }
            Command::DesaturateTarget {
                target,
                saturation,
                brightness,
                tint,
            } => {
                self.bytes.push(op::DESATURATE_TARGET);
                self.u64(*target);
                self.floats(&[*saturation, *brightness]);
                self.floats(tint);
            }
            Command::PublishEditorPreview {
                handle,
                is_render_target,
                is_thumbnail,
            } => {
                self.bytes.push(op::PUBLISH_EDITOR_PREVIEW);
                self.u64(*handle);
                self.bytes
                    .push(u8::from(*is_render_target) | (u8::from(*is_thumbnail) << 1));
            }
            Command::SelectionOutline {
                target,
                mask,
                primary_color,
                child_color,
                thickness,
            } => {
                self.bytes.push(op::SELECTION_OUTLINE);
                self.u64(*target);
                self.u64(*mask);
                self.floats(primary_color);
                self.floats(child_color);
                self.floats(&[*thickness]);
            }
            Command::Draw(d) => {
                let props = batch.properties(d.properties);
                let prop_ids: Vec<u32> = props.iter().map(|(name, _)| self.intern(*name)).collect();
                self.bytes.push(op::DRAW);
                self.u64(d.mesh);
                self.u32(d.submesh as u32);
                self.u64(d.material);
                self.u32(d.pass as u32);
                self.floats(&d.model);
                self.floats(&d.color);
                self.u64(d.main_texture);
                self.bytes.push(
                    d.clip.is_some() as u8
                        | ((d.raw_winding as u8) << 1)
                        | ((d.flip_winding as u8) << 2)
                        | d.tint.flags(),
                );
                self.floats(&d.clip.unwrap_or_default());
                self.u32(props.len() as u32);
                for (id, (_, value)) in prop_ids.into_iter().zip(props) {
                    self.write_property_body(id, value);
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn define_string_bytes(id: u32, s: &str) -> Vec<u8> {
        let mut b = vec![op::DEFINE_STRING];
        b.extend_from_slice(&id.to_le_bytes());
        b.extend_from_slice(&(s.len() as u32).to_le_bytes());
        b.extend_from_slice(s.as_bytes());
        b
    }

    #[test]
    fn round_trip() {
        let mut batch = CommandBatch::new();
        batch.push(Command::Plugin(PluginCall::Event {
            callback: 0x7f00_0000_1000,
            id: 12,
        }));
        batch.push(Command::Plugin(PluginCall::EventAndData {
            callback: 0x7f00_0000_1000,
            id: -3,
            data: 0x55aa,
        }));
        batch.push(Command::Plugin(PluginCall::TextureUpdate {
            callback: 1,
            texture: 7,
            user_data: 13,
            v2: true,
            format: 8,
            bytes_per_pixel: 4,
        }));
        batch.push(Command::Plugin(PluginCall::TextureUpdate {
            callback: 1,
            texture: 7,
            user_data: 12,
            v2: false,
            format: 4,
            bytes_per_pixel: 4,
        }));
        batch.push(Command::Plugin(PluginCall::CustomBlit {
            callback: 2,
            command: 3,
            source: 9,
            destination: 0x5500_0000_0000_0011,
            param: 77,
            flags: 5,
        }));
        batch.push(Command::ResolveTexture {
            texture: 42,
            destination: 42,
        });
        batch.push(Command::ResolveFramebuffer {
            source: 0,
            destination: 42,
            retained: true,
            screen_camera: true,
            screen_rect: Some([4, -5, 24, 18]),
        });
        batch.push(Command::GenerateMips { texture: 42 });
        batch.push(Command::BeginFrame {
            screen_width: 960,
            screen_height: 540,
            color_space: 1,
            fixed_game_view: true,
        });
        batch.push(Command::SetTarget {
            color: 0,
            depth: 0,
            mip: 0,
            slice: 0,
            extra: ArenaRange::EMPTY,
        });
        let extra = batch.push_targets(&[6, 8]);
        batch.push(Command::SetTarget {
            color: 5,
            depth: 7,
            mip: 0,
            slice: 0,
            extra,
        });
        batch.push(Command::Clear {
            flags: clear::COLOR | clear::DEPTH,
            color: [0.1, 0.2, 0.3, 1.0],
            depth: 1.0,
            stencil: 0,
        });
        batch.push(Command::Viewport([0.0, 0.0, 480.0, 540.0]));
        batch.push(Command::Camera {
            view: [1.0; 16],
            projection: [2.0; 16],
            flags: camera::OVERLAY,
            clip_planes: None,
        });
        batch.push(Command::Camera {
            view: [1.0; 16],
            projection: [2.0; 16],
            flags: camera::PROPERTIES | camera::CLIP_PLANES,
            clip_planes: Some([0.3, 1000.0]),
        });
        batch.push(Command::Global(
            "_Tint".into(),
            PropertyValue::Vector([1.0, 0.5, 0.25, 1.0]),
        ));
        batch.push(Command::Keyword("FOG_LINEAR".into(), true));
        batch.push(Command::MeshInstance { index: 7, count: 9 });
        batch.push(Command::InstanceMultiplier(0));
        batch.push(Command::InstanceMultiplier(3));
        batch.push(Command::ScreenStandIn(42));
        batch.push(Command::ScreenStandIn(0));
        let vis = batch.push_visible(&[3, 1, 2]);
        batch.push(Command::DotsDraw(DotsDraw {
            header: [
                1,
                17,
                0x3f80_0000,
                0,
                0,
                0x3f00_0000,
                0x3f00_0000,
                0x3f00_0000,
            ],
            window_offset: 256,
            window_size: 16384,
            indirect: 0,
            visible: vis,
        }));
        batch.push(Command::DotsDraw(DotsDraw {
            header: [0; DOTS_HEADER_WORDS],
            window_offset: 0,
            window_size: 0,
            indirect: 0x8000_0040,
            visible: ArenaRange::EMPTY,
        }));
        batch.push(Command::DrawShape {
            topology: DRAW_SHAPE_LINES,
            base_vertex: -4,
            count: 0,
        });
        batch.push(Command::DrawShape {
            topology: DRAW_SHAPE_MESH_TOPOLOGY,
            base_vertex: 65536,
            count: 7,
        });
        batch.push(Command::RenderPipeline("UniversalPipeline".into()));
        let tags = batch.push_names(["UniversalForward".into(), "SRPDefaultUnlit".into()]);
        batch.push(Command::PassTags(tags));
        batch.push(Command::DepthBias {
            bias: 1.0,
            slope: 2.5,
        });
        batch.push(Command::StateOverride(Some(StateOverride {
            mask: state_mask::DEPTH | state_mask::STENCIL,
            blend: [15, 1, 0, 1, 0, 0, 0],
            cull: 2,
            offset_units: -1,
            offset_factor: 0.5,
            conservative: true,
            zwrite: false,
            ztest: 4,
            stencil_enabled: true,
            stencil_ref: 3,
            stencil_read_mask: 255,
            stencil_write_mask: 7,
            stencil: [3, 2, 0, 0, 8, 0, 0, 0],
        })));
        batch.push(Command::StateOverride(None));
        batch.push(Command::ColorSpace(1));
        batch.push(Command::Anisotropy {
            mode: 2,
            forced_min: 9,
            global_max: 16,
        });
        batch.push(Command::MipmapLimit(2));
        batch.push(Command::SetShadowSamplingMode {
            texture: 42,
            compare: false,
            filter: Some(0),
        });
        batch.push(Command::SetShadowSamplingMode {
            texture: 42,
            compare: true,
            filter: None,
        });
        batch.push(Command::DefaultRenderingLayer(0));
        batch.push(Command::DefaultRenderingLayer(1));
        batch.push(Command::SignalFence(1));
        batch.push(Command::SignalFence(42));
        let draw_props = batch.push_properties([
            ("_Glow".into(), PropertyValue::Float(2.0)),
            ("_M".into(), PropertyValue::Matrix([4.0; 16])),
            (
                "_Tex".into(),
                PropertyValue::Texture {
                    handle: 5,
                    st: [1.0, 1.0, 0.0, 0.0],
                },
            ),
        ]);
        batch.push(Command::Draw(Draw {
            mesh: 7,
            submesh: 1,
            material: 9,
            pass: -1,
            model: [3.0; 16],
            color: [1.0; 4],
            main_texture: 0,
            clip: Some([1.0, 2.0, 3.0, 4.0]),
            raw_winding: true,
            flip_winding: true,
            tint: DrawTint::Vertices,
            properties: draw_props,
        }));
        batch.push(Command::CopyTexture {
            source: 3,
            source_slice: 0,
            source_mip: 1,
            source_rect: [1, 2, -1, 4],
            destination: 4,
            destination_slice: 2,
            destination_mip: 0,
            destination_x: 5,
            destination_y: 6,
        });
        batch.push(Command::CopyDepth {
            source: 0,
            destination: 4,
        });
        batch.push(Command::CopyTextureAlpha {
            source: 3,
            destination: 5,
            destination_slice: 2,
        });
        batch.push(Command::MeshBuffers(Box::new(MeshBuffers {
            mesh: 7,
            source_slot: 0,
            vertex_mask: u32::MAX,
            vertices: 4,
            streams: [(8, 12), (0, 0), (0, 0), (0, 0)],
            attributes: vec![[0, 0, 3, 0]],
            indices: 9,
            index_size: 2,
            index_count: 6,
            submeshes: vec![[2, 4, 2]],
        })));
        batch.push(Command::CreateBuffer {
            handle: 8,
            size: 64,
            usage: buffer::STRUCTURED,
        });
        let data = batch.push_bytes(&[1, 2, 3, 4]);
        batch.push(Command::BufferData {
            handle: 8,
            offset: 4,
            data,
        });
        let d_kw = batch.push_names(["ON".into()]);
        let d_props = batch.push_properties([
            ("_Values".into(), PropertyValue::Buffer(8)),
            (
                "_W".into(),
                PropertyValue::Array {
                    components: 4,
                    data: vec![1.0; 8].into(),
                },
            ),
            ("_Out".into(), PropertyValue::Image { handle: 3, mip: 1 }),
        ]);
        batch.push(Command::Dispatch(Dispatch {
            file: "Assets/A.compute".into(),
            kernel: "CSMain".into(),
            keywords: d_kw,
            groups: [2, 3, 1],
            indirect: None,
            properties: d_props,
        }));
        batch.push(Command::CopyBuffer {
            source: 8,
            source_offset: 4,
            destination: 9,
            destination_offset: 12,
            size: 16,
        });
        batch.push(Command::SetCounter {
            buffer: 8,
            value: 7,
        });
        batch.push(Command::CopyCounter {
            source: 8,
            destination: 9,
            offset: 4,
        });
        let d2_props = batch.push_properties([("_Values".into(), PropertyValue::Buffer(8))]);
        batch.push(Command::Dispatch(Dispatch {
            file: "Assets/A.compute".into(),
            kernel: "CSMain".into(),
            keywords: ArenaRange::EMPTY,
            groups: [0, 0, 0],
            indirect: Some((9, 12)),
            properties: d2_props,
        }));
        batch.push(Command::ReleaseBuffer(8));
        batch.push(Command::EndFrame);

        let mut w = Writer::default();
        w.write_batch(&batch);
        assert_eq!(parse(&w.bytes).unwrap(), batch);
        assert!(parse(&w.bytes[..w.bytes.len() - 2]).is_err());
    }

    /// Render protocol 6: only sampled bindings may name a depth element; any other reserved
    /// handle bit is an error, and the "no depth" sentinel stays valid.
    #[test]
    fn handle_element_bits() {
        let depth = 7 | handle::DEPTH_ELEMENT;
        let texture = |h| PropertyValue::Texture {
            handle: h,
            st: [1.0, 1.0, 0.0, 0.0],
        };
        let encode = |command: Command| {
            let mut w = Writer::default();
            w.write(&command);
            parse(&w.bytes)
        };
        let stencil = 7 | handle::STENCIL_ELEMENT;
        assert!(encode(Command::Global("_Src".into(), texture(depth))).is_ok());
        assert!(encode(Command::Global("_Src".into(), texture(stencil))).is_ok());
        assert!(
            encode(Command::Global(
                "_Src".into(),
                texture(7 | handle::DEPTH_ELEMENT | handle::STENCIL_ELEMENT)
            ))
            .is_err()
        );
        assert!(
            encode(Command::Global(
                "_Src".into(),
                texture(handle::DEPTH_ELEMENT)
            ))
            .is_err()
        );
        assert!(
            encode(Command::Global(
                "_Src".into(),
                texture(handle::STENCIL_ELEMENT)
            ))
            .is_err()
        );
        let set_target = |color, depth| Command::SetTarget {
            color,
            depth,
            mip: 0,
            slice: 0,
            extra: ArenaRange::EMPTY,
        };
        assert!(encode(set_target(7, NO_TEXTURE)).is_ok());
        // A None target binds nothing.
        assert!(encode(set_target(NO_TEXTURE, NO_TEXTURE)).is_ok());
        assert!(encode(set_target(depth, 0)).is_err());
        assert!(encode(set_target(7, depth)).is_err());
        assert!(encode(Command::GenerateMips { texture: depth }).is_err());
        assert!(
            encode(Command::SetShadowSamplingMode {
                texture: depth,
                compare: true,
                filter: None,
            })
            .is_err()
        );
        assert!(
            encode(Command::SetShadowSamplingMode {
                texture: 7,
                compare: true,
                filter: Some(9),
            })
            .is_err()
        );
        assert!(
            encode(Command::ResolveTexture {
                texture: depth,
                destination: 42
            })
            .is_err()
        );
        let encode_dispatch = |prop: PropertyValue| {
            let mut b = CommandBatch::new();
            let props = b.push_properties([("_Src".into(), prop)]);
            b.push(Command::Dispatch(Dispatch {
                file: "k.compute".into(),
                kernel: "Main".into(),
                keywords: ArenaRange::EMPTY,
                groups: [1, 1, 1],
                indirect: None,
                properties: props,
            }));
            let mut w = Writer::default();
            w.write_batch(&b);
            parse(&w.bytes)
        };
        let stencil = 7 | handle::STENCIL_ELEMENT;
        assert!(encode_dispatch(texture(7)).is_ok());
        assert!(encode_dispatch(texture(depth)).is_ok());
        assert!(encode_dispatch(texture(stencil)).is_ok());
        assert!(encode_dispatch(texture(handle::DEPTH_ELEMENT)).is_err());
        assert!(encode_dispatch(texture(handle::STENCIL_ELEMENT)).is_err());
        assert!(
            encode_dispatch(texture(7 | handle::DEPTH_ELEMENT | handle::STENCIL_ELEMENT)).is_err()
        );
        assert!(
            encode_dispatch(PropertyValue::Image {
                handle: depth,
                mip: 0,
            })
            .is_err(),
            "writable images require a plain handle"
        );
        assert_eq!(handle::split(depth), (7, true));
        assert_eq!(handle::split(stencil), (7, false));
        assert_eq!(handle::split_element(depth), (7, handle::Element::Depth));
        assert_eq!(
            handle::split_element(stencil),
            (7, handle::Element::Stencil)
        );
        assert_eq!(handle::split_element(7), (7, handle::Element::Default));
        assert_eq!(handle::split(7), (7, false));
        // The renderer's own textures keep their handles through a sampled binding.
        let grab = handle::PLAIN_MAX - 3;
        assert_eq!(handle::split(grab), (grab, false));
        assert_eq!(handle::sampled(grab, "grab"), Ok(grab));
    }

    /// One render protocol 8 `DrawIndices` as bytes: opcode 28, buffer, index size, first index,
    /// index count.
    fn draw_indices_bytes(buffer: u64, size: u8, first: u32, count: u32) -> Vec<u8> {
        let mut bytes = vec![28u8];
        bytes.extend_from_slice(&buffer.to_le_bytes());
        bytes.push(size);
        bytes.extend_from_slice(&first.to_le_bytes());
        bytes.extend_from_slice(&count.to_le_bytes());
        bytes
    }

    /// Render protocol 8: a draw's 16-bit indices from a buffer decode between its setup and the
    /// next command, and encode back to the same bytes.
    #[test]
    fn draw_indices_round_trip() {
        let mut w = Writer::default();
        w.write(&Command::DrawSetup {
            instances: 3,
            args: 0,
            offset: 0,
            indexed: false,
        });
        let at = w.bytes.len();
        w.bytes.extend_from_slice(&draw_indices_bytes(7, 2, 6, 12));
        w.write(&Command::EndFrame);
        let commands = parse(&w.bytes).unwrap();
        assert_eq!(commands.len(), 3);
        assert_eq!(
            format!("{:?}", commands[1]),
            "DrawIndices { buffer: 7, size: 2, first: 6, count: 12 }"
        );
        let mut again = Writer::default();
        again.write_batch(&commands);
        assert_eq!(again.bytes, w.bytes);
        assert_eq!(w.bytes[at..at + 18], draw_indices_bytes(7, 2, 6, 12)[..]);
        // The last index a range can end at.
        let last = draw_indices_bytes(1, 2, u32::MAX - 1, 1);
        assert_eq!(
            format!("{:?}", parse(&last).unwrap()),
            format!(
                "[DrawIndices {{ buffer: 1, size: 2, first: {}, count: 1 }}]",
                u32::MAX - 1
            )
        );
    }

    fn global_array_bytes(string_id: u32, kind: u8, id: u32, data: Option<&[f32]>) -> Vec<u8> {
        let mut b = vec![op::GLOBAL];
        b.extend(string_id.to_le_bytes());
        b.push(kind);
        b.extend(id.to_le_bytes());
        if let Some(data) = data {
            b.extend(4u32.to_le_bytes());
            b.extend((data.len() as u32).to_le_bytes());
            for f in data {
                b.extend(f.to_le_bytes());
            }
        }
        b
    }

    /// A shared array is decoded once and every reference to it in the same stream shares its
    /// data; ids are dense from 0, and a reference before its definition (or a definition out of
    /// order) is malformed.
    #[test]
    fn shared_arrays_are_referenced_without_copies() {
        let values = [1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, 8.0];
        let mut bytes = define_string_bytes(1, "_A");
        bytes.extend(define_string_bytes(2, "_B"));
        bytes.extend(global_array_bytes(1, kind::SHARED_ARRAY, 0, Some(&values)));
        bytes.extend(global_array_bytes(2, kind::ARRAY_REF, 0, None));
        let commands = parse(&bytes).unwrap();
        let [
            Command::Global(
                a,
                PropertyValue::Array {
                    components: 4,
                    data: first,
                },
            ),
            Command::Global(
                b,
                PropertyValue::Array {
                    components: 4,
                    data: second,
                },
            ),
        ] = commands.commands()
        else {
            panic!("{commands:?}");
        };
        assert_eq!((a.as_str(), b.as_str()), ("_A", "_B"));
        assert_eq!(&first[..], &values);
        assert!(Arc::ptr_eq(first, second));
        let mut bad_ref = define_string_bytes(1, "_B");
        bad_ref.extend(global_array_bytes(1, kind::ARRAY_REF, 0, None));
        assert!(parse(&bad_ref).is_err());
        let mut bad_def = define_string_bytes(1, "_A");
        bad_def.extend(global_array_bytes(1, kind::SHARED_ARRAY, 1, Some(&values)));
        assert!(parse(&bad_def).is_err());
        // Each stream numbers its own arrays.
        let mut twice = define_string_bytes(1, "_A");
        twice.extend(define_string_bytes(2, "_B"));
        twice.extend(global_array_bytes(1, kind::SHARED_ARRAY, 0, Some(&values)));
        twice.extend(global_array_bytes(
            1,
            kind::SHARED_ARRAY,
            1,
            Some(&values[..4]),
        ));
        twice.extend(global_array_bytes(2, kind::ARRAY_REF, 1, None));
        let commands = parse(&twice).unwrap();
        assert!(
            matches!(&commands[2], Command::Global(_, PropertyValue::Array { data, .. }) if data.len() == 4)
        );
    }

    /// Stream-local string interning resets cleanly per stream, supports empty/Unicode/long names,
    /// deduplicates repeated names on the wire, and rejects undefined, duplicate/out-of-order,
    /// truncated, or non-UTF-8 string definitions.
    #[test]
    fn string_interning_resets_per_stream_and_validates_malformed_inputs() {
        let long_name = "_".to_string() + &"LongPropName".repeat(40);
        let unicode_name = "_Цвет_日本語_🔥";
        let names = ["", unicode_name, long_name.as_str(), "_Repeated"];

        // Session 1: repeated uses emit DEFINE_STRING only once per unique non-empty name
        // (empty string is always built-in id 0 and emits no definition).
        let mut batch1 = CommandBatch::new();
        for _ in 0..4 {
            for &name in &names {
                batch1.push(Command::Global(name.into(), PropertyValue::Float(1.5)));
            }
        }
        let mut w1 = Writer::default();
        w1.write_batch(&batch1);
        let parsed1 = parse(&w1.bytes).unwrap();
        assert_eq!(parsed1, batch1);
        // Wire size: 3 unique non-empty definitions + 16 compact Global commands (10 bytes each).
        let expected_def_bytes: usize = names
            .iter()
            .filter(|s| !s.is_empty())
            .map(|s| 1 + 4 + 4 + s.len())
            .sum();
        assert_eq!(w1.bytes.len(), expected_def_bytes + 16 * (1 + 4 + 1 + 4));

        // Session 2 (independent stream / domain reload): local ID 1 maps to a different string.
        let mut batch2 = CommandBatch::new();
        batch2.push(Command::Keyword("SHADOWS_DEPTH".into(), true));
        batch2.push(Command::RenderPipeline("UniversalPipeline".into()));
        let tags = batch2.push_names(["UniversalForward".into(), unicode_name.into()]);
        batch2.push(Command::PassTags(tags));
        let mut w2 = Writer::default();
        w2.write_batch(&batch2);
        let parsed2 = parse(&w2.bytes).unwrap();
        assert_eq!(parsed2, batch2);

        // Built-in ID 0 always resolves to "" without any DEFINE_STRING.
        let empty_rp = [op::RENDER_PIPELINE, 0, 0, 0, 0];
        let parsed_empty = parse(&empty_rp).unwrap();
        assert_eq!(
            parsed_empty.commands(),
            &[Command::RenderPipeline(PropName::EMPTY)]
        );

        // Undefined string ID in Keyword and RenderPipeline.
        let undef_kw = [op::KEYWORD, 1, 0, 0, 0, 1];
        assert!(parse(&undef_kw).is_err());
        let undef_rp = [op::RENDER_PIPELINE, 1, 0, 0, 0];
        assert!(parse(&undef_rp).is_err());

        // Out-of-order DEFINE_STRING ID (0 or 2 where 1 expected).
        assert!(parse(&define_string_bytes(0, "_Zero")).is_err());
        assert!(parse(&define_string_bytes(2, "_Bad")).is_err());

        // Duplicate DEFINE_STRING ID (1 defined twice).
        let mut dup = define_string_bytes(1, "_A");
        dup.extend(define_string_bytes(1, "_B"));
        assert!(parse(&dup).is_err());

        // Invalid UTF-8 in DEFINE_STRING.
        let mut bad_utf8 = vec![op::DEFINE_STRING];
        bad_utf8.extend_from_slice(&1u32.to_le_bytes());
        bad_utf8.extend_from_slice(&2u32.to_le_bytes());
        bad_utf8.extend_from_slice(&[0xFF, 0xFE]);
        assert!(parse(&bad_utf8).is_err());

        // Truncated DEFINE_STRING.
        let good_def = define_string_bytes(1, "_Hello");
        for end in 1..good_def.len() {
            assert!(parse(&good_def[..end]).is_err(), "truncated at {end}");
        }
    }

    /// Dropping a parsed `CommandBatch` returns its backing buffers to the pool so steady-state
    /// parses reuse memory without re-growing per frame.
    #[test]
    fn command_batch_pool_recycles_capacities() {
        let mut src = CommandBatch::new();
        let props = src.push_properties([
            ("_A".into(), PropertyValue::Float(1.0)),
            ("_B".into(), PropertyValue::Vector([1.0, 2.0, 3.0, 4.0])),
        ]);
        for i in 0..64u64 {
            src.push(Command::Draw(Draw {
                mesh: i + 1,
                submesh: 0,
                material: 1,
                pass: 0,
                model: [0.0; 16],
                color: [1.0; 4],
                tint: DrawTint::None,
                main_texture: 0,
                clip: None,
                raw_winding: false,
                flip_winding: false,
                properties: props,
            }));
        }
        let mut w = Writer::default();
        w.write_batch(&src);

        let first = parse(&w.bytes).unwrap();
        assert_eq!(first.len(), 64);
        assert_eq!(first.properties.len(), 128);
        drop(first);

        let second = parse(&w.bytes).unwrap();
        assert_eq!(second, src);
        assert!(second.commands.capacity() >= 64);
        assert!(second.properties.capacity() >= 128);
    }

    /// A malformed or truncated `DrawIndices` is an error, never a draw: no buffer, indices of
    /// another size, no indices, a range past `u32`, or the stream ending inside the command.
    #[test]
    fn malformed_draw_indices_are_rejected() {
        for bad in [
            draw_indices_bytes(0, 2, 0, 3),
            draw_indices_bytes(7, 8, 0, 3),
            draw_indices_bytes(7, 3, 0, 3),
            draw_indices_bytes(7, 1, 0, 3),
            draw_indices_bytes(7, 0, 0, 3),
            draw_indices_bytes(7, 2, 0, 0),
            draw_indices_bytes(7, 2, u32::MAX, 1),
            draw_indices_bytes(7, 2, 1, u32::MAX),
        ] {
            assert!(parse(&bad).is_err(), "{bad:?}");
        }
        let good = draw_indices_bytes(7, 2, 0, 3);
        for end in 1..good.len() {
            assert!(parse(&good[..end]).is_err(), "truncated at {end}");
        }
    }

    /// A `DrawShape` of a topology other than the list ones or the mesh's own is an error, and so
    /// is one cut short.
    #[test]
    fn malformed_draw_shapes_are_rejected() {
        let shape = |topology: u8| {
            let mut bytes = vec![op::DRAW_SHAPE, topology];
            bytes.extend_from_slice(&4i32.to_le_bytes());
            bytes.extend_from_slice(&9u32.to_le_bytes());
            bytes
        };
        for topology in [1u8, 2, 6, 0xFE] {
            assert!(parse(&shape(topology)).is_err(), "topology {topology}");
        }
        // A line strip is read from a mesh's or a buffer's indices too.
        assert!(parse(&shape(DRAW_SHAPE_LINE_STRIP)).is_ok());
        let good = shape(DRAW_SHAPE_POINTS);
        assert_eq!(
            parse(&good).unwrap(),
            CommandBatch::from(vec![Command::DrawShape {
                topology: DRAW_SHAPE_POINTS,
                base_vertex: 4,
                count: 9
            }])
        );
        for end in 1..good.len() {
            assert!(parse(&good[..end]).is_err(), "truncated at {end}");
        }
    }

    #[test]
    fn a_draws_tint_travels_in_its_flags_beside_the_others() {
        for tint in [DrawTint::None, DrawTint::Vertices, DrawTint::Constant] {
            for others in [0u8, 1, 2, 4, 7] {
                let flags = others | tint.flags();
                assert_eq!(DrawTint::from_flags(flags), tint);
                assert_eq!(flags & 7, others);
            }
        }
    }

    #[test]
    fn draw_indices_need_native_api_18() {
        assert!(parse(&draw_indices_bytes(7, 2, 0, 3)).is_ok());
        let wide = draw_indices_bytes(7, 4, 2, 3);
        let commands = parse(&wide).unwrap();
        assert_eq!(
            format!("{commands:?}"),
            "[DrawIndices { buffer: 7, size: 4, first: 2, count: 3 }]"
        );
        let mut w = Writer::default();
        w.write(&commands[0]);
        assert_eq!(w.bytes, wide);
    }

    /// Render protocol 7's commands keep their bytes: a draw setup is still opcode 22 and its
    /// 17 bytes, with nothing after it.
    #[test]
    fn draw_setup_bytes_are_unchanged() {
        let mut w = Writer::default();
        w.write(&Command::DrawSetup {
            instances: 4,
            args: 9,
            offset: 20,
            indexed: true,
        });
        let mut expected = vec![22u8];
        expected.extend_from_slice(&4u32.to_le_bytes());
        expected.extend_from_slice(&9u64.to_le_bytes());
        expected.extend_from_slice(&20u32.to_le_bytes());
        expected.push(1);
        assert_eq!(w.bytes, expected);
    }

    #[test]
    fn instanced_batch_draw_index_range_and_srp_batching_round_trip() {
        let mut batch = CommandBatch::default();
        let m0: [f32; 16] = [
            1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 2.0, 3.0, 4.0, 1.0,
        ];
        let m1: [f32; 16] = [
            2.0, 0.0, 0.0, 0.0, 0.0, 2.0, 0.0, 0.0, 0.0, 0.0, 2.0, 0.0, -1.0, 0.5, 8.0, 1.0,
        ];
        let mut all_floats = Vec::new();
        all_floats.extend_from_slice(&m0);
        all_floats.extend_from_slice(&m1);
        // lightmap ST (2 x 4)
        all_floats.extend_from_slice(&[0.5, 0.5, 0.1, 0.2, 0.25, 0.25, 0.5, 0.75]);
        // lod fade (2 x 2)
        all_floats.extend_from_slice(&[0.8, 0.125, 0.4, 0.25]);
        // terrain patch data (2 x 4)
        all_floats.extend_from_slice(&[0.0, 16.0, 1.0, 0.0, 32.0, 48.0, 2.0, 0.0]);
        let r = batch.push_floats(&all_floats);
        batch.push(Command::InstancedBatch(InstancedBatch {
            count: 2,
            flags: INSTANCED_BATCH_HAS_LIGHTMAP_ST
                | INSTANCED_BATCH_HAS_LOD_FADE
                | INSTANCED_BATCH_HAS_TERRAIN_PATCH_DATA,
            floats: r,
        }));
        batch.push(Command::DrawIndexRange {
            first_index: 120,
            index_count: 360,
            base_vertex: -4,
        });
        batch.push(Command::SrpBatching(true));
        batch.push(Command::SrpBatching(false));

        let mut w = Writer::default();
        w.write_batch(&batch);
        let decoded = parse(&w.bytes).expect("round-trip decode");
        assert_eq!(decoded, batch);
        match &decoded.commands()[0] {
            Command::InstancedBatch(b) => {
                assert_eq!(b.count, 2);
                assert_eq!(decoded.floats(b.floats), all_floats.as_slice());
            }
            other => panic!("expected InstancedBatch, got {other:?}"),
        }

        // Reject unknown flags, count=0, and truncated payloads.
        let mut bad_flags = vec![op::INSTANCED_BATCH, 1, 0, 0, 0, 0x80];
        bad_flags.extend_from_slice(&[0u8; 64]);
        assert!(parse(&bad_flags).is_err());
        let zero_count = vec![op::INSTANCED_BATCH, 0, 0, 0, 0, 0];
        assert!(parse(&zero_count).is_err());
        assert!(parse(&w.bytes[..w.bytes.len() - 1]).is_err());
    }

    #[test]
    fn draw_reuse_properties_reuses_previous_slice_and_rejects_invalid_uses() {
        let mut batch = CommandBatch::default();
        let props = batch.push_properties([(
            PropName::intern("_BaseColor"),
            PropertyValue::Vector([0.2, 0.4, 0.6, 1.0]),
        )]);
        let d1 = Draw {
            mesh: 1,
            submesh: 0,
            material: 10,
            pass: 0,
            model: [0.0; 16],
            color: [1.0; 4],
            main_texture: 0,
            clip: None,
            properties: props,
            flip_winding: false,
            raw_winding: false,
            tint: DrawTint::None,
        };
        let mut w = Writer::default();
        w.write_in(&Command::Draw(d1.clone()), &batch);

        // Manually encode a second op::DRAW with DRAW_FLAG_REUSE_PROPERTIES (bit 5 = 32)
        // and no inline property count/payload.
        w.bytes.push(op::DRAW);
        w.bytes.extend_from_slice(&2u64.to_le_bytes()); // mesh
        w.bytes.extend_from_slice(&0u32.to_le_bytes()); // submesh
        w.bytes.extend_from_slice(&10u64.to_le_bytes()); // material
        w.bytes.extend_from_slice(&0i32.to_le_bytes()); // pass
        for _ in 0..16 {
            w.bytes.extend_from_slice(&0.0f32.to_le_bytes());
        }
        for _ in 0..4 {
            w.bytes.extend_from_slice(&1.0f32.to_le_bytes());
        }
        w.bytes.extend_from_slice(&0u64.to_le_bytes()); // main_texture
        w.bytes.push(32); // DRAW_FLAG_REUSE_PROPERTIES
        w.bytes.extend_from_slice(&[0u8; 16]); // clip rect (always encoded)

        let decoded = parse(&w.bytes).expect("decode draw with reuse_properties");
        assert_eq!(decoded.commands().len(), 2);
        let p0 = match &decoded.commands()[0] {
            Command::Draw(d) => decoded.properties(d.properties),
            other => panic!("expected Draw, got {other:?}"),
        };
        let p1 = match &decoded.commands()[1] {
            Command::Draw(d) => decoded.properties(d.properties),
            other => panic!("expected Draw, got {other:?}"),
        };
        assert_eq!(p0, p1);

        // Reject REUSE_PROPERTIES when no prior draw exists.
        let mut orphan = vec![op::DRAW];
        orphan.extend_from_slice(&1u64.to_le_bytes());
        orphan.extend_from_slice(&0u32.to_le_bytes());
        orphan.extend_from_slice(&10u64.to_le_bytes());
        orphan.extend_from_slice(&0i32.to_le_bytes());
        orphan.extend_from_slice(&[0u8; 64 + 16 + 8]);
        orphan.push(32);
        orphan.extend_from_slice(&[0u8; 16]);
        assert!(parse(&orphan).is_err());
    }

    #[test]
    fn session_string_table_persists_across_streams_and_resets_cleanly() {
        // Serialize against any concurrent test touching SESSION_STRINGS.
        static GUARD: Mutex<()> = Mutex::new(());
        let _lock = GUARD.lock().unwrap_or_else(|e| e.into_inner());
        reset_session_strings();

        // Stream 1: defines id 1 = "_MainTex" and id 2 = "_BaseColor", then sets global float for id 1.
        let mut s1 = Vec::new();
        let push_def = |buf: &mut Vec<u8>, id: u32, name: &str| {
            buf.push(op::DEFINE_STRING);
            buf.extend_from_slice(&id.to_le_bytes());
            buf.extend_from_slice(&(name.len() as u32).to_le_bytes());
            buf.extend_from_slice(name.as_bytes());
        };
        push_def(&mut s1, 1, "_MainTex");
        push_def(&mut s1, 2, "_BaseColor");
        s1.push(op::GLOBAL);
        s1.extend_from_slice(&1u32.to_le_bytes());
        s1.push(kind::FLOAT);
        s1.extend_from_slice(&2.5f32.to_le_bytes());

        let b1 = parse_session(&s1, true).expect("stream 1 defines");
        assert_eq!(b1.commands().len(), 1);
        match &b1.commands()[0] {
            Command::Global(name, PropertyValue::Float(v)) => {
                assert_eq!(name.as_str(), "_MainTex");
                assert_eq!(*v, 2.5);
            }
            other => panic!("unexpected command: {other:?}"),
        }

        // Stream 2: NO DEFINE_STRING opcodes at all; references id 2 directly under read lock.
        let mut s2 = Vec::new();
        s2.push(op::GLOBAL);
        s2.extend_from_slice(&2u32.to_le_bytes());
        s2.push(kind::FLOAT);
        s2.extend_from_slice(&7.0f32.to_le_bytes());

        let b2 = parse_session(&s2, false).expect("stream 2 reuses session table");
        assert_eq!(b2.commands().len(), 1);
        match &b2.commands()[0] {
            Command::Global(name, PropertyValue::Float(v)) => {
                assert_eq!(name.as_str(), "_BaseColor");
                assert_eq!(*v, 7.0);
            }
            other => panic!("unexpected command: {other:?}"),
        }

        // Stream 3: appends new id 3 = "_SpecColor" while referencing earlier id 1.
        let mut s3 = Vec::new();
        push_def(&mut s3, 3, "_SpecColor");
        s3.push(op::GLOBAL);
        s3.extend_from_slice(&3u32.to_le_bytes());
        s3.push(kind::INT);
        s3.extend_from_slice(&9i32.to_le_bytes());

        let b3 = parse_session(&s3, true).expect("stream 3 appends id 3");
        match &b3.commands()[0] {
            Command::Global(name, PropertyValue::Int(v)) => {
                assert_eq!(name.as_str(), "_SpecColor");
                assert_eq!(*v, 9);
            }
            other => panic!("unexpected command: {other:?}"),
        }

        // Session teardown reset clears the table so old IDs are rejected until redefined.
        reset_session_strings();
        assert!(parse_session(&s2, false).is_err());

        // Redefining id 1 after reset succeeds cleanly.
        let mut s4 = Vec::new();
        push_def(&mut s4, 1, "_AfterReset");
        s4.push(op::GLOBAL);
        s4.extend_from_slice(&1u32.to_le_bytes());
        s4.push(kind::INT);
        s4.extend_from_slice(&4i32.to_le_bytes());
        let b4 = parse_session(&s4, true).expect("stream 4 after reset");
        match &b4.commands()[0] {
            Command::Global(name, PropertyValue::Int(v)) => {
                assert_eq!(name.as_str(), "_AfterReset");
                assert_eq!(*v, 4);
            }
            other => panic!("unexpected command: {other:?}"),
        }
        reset_session_strings();
    }

    #[test]
    fn desaturate_target_round_trip_and_truncation_rejection() {
        let cmd = Command::DesaturateTarget {
            target: 42,
            saturation: 0.15,
            brightness: 0.65,
            tint: [0.85, 0.9, 1.0, 1.0],
        };
        let mut w = Writer::default();
        w.write(&cmd);
        assert_eq!(w.bytes[0], op::DESATURATE_TARGET);
        assert_eq!(w.bytes.len(), 1 + 8 + 4 + 4 + 16);
        let decoded = parse(&w.bytes).expect("desaturate target decode");
        assert_eq!(decoded, CommandBatch::from(vec![cmd]));
        for end in 1..w.bytes.len() {
            assert!(parse(&w.bytes[..end]).is_err(), "truncated at {end}");
        }
    }

    #[test]
    fn publish_editor_preview_round_trip_and_truncation_rejection() {
        for (is_render_target, is_thumbnail) in [(true, false), (false, true), (true, true)] {
            let cmd = Command::PublishEditorPreview {
                handle: 0x1234_5678_9abc_def0,
                is_render_target,
                is_thumbnail,
            };
            let mut w = Writer::default();
            w.write(&cmd);
            assert_eq!(w.bytes[0], op::PUBLISH_EDITOR_PREVIEW);
            assert_eq!(w.bytes.len(), 1 + 8 + 1);
            let decoded = parse(&w.bytes).expect("publish editor preview decode");
            assert_eq!(decoded, CommandBatch::from(vec![cmd]));
            for end in 1..w.bytes.len() {
                assert!(parse(&w.bytes[..end]).is_err(), "truncated at {end}");
            }
        }
    }

    #[test]
    fn selection_outline_round_trip_and_truncation_rejection() {
        let cmd = Command::SelectionOutline {
            target: 0,
            mask: 99,
            primary_color: [1.0, 0.42, 0.0, 0.96],
            child_color: [0.37, 0.61, 1.0, 0.85],
            thickness: 2.0,
        };
        let mut w = Writer::default();
        w.write(&cmd);
        assert_eq!(w.bytes[0], op::SELECTION_OUTLINE);
        assert_eq!(w.bytes.len(), 1 + 8 + 8 + 16 + 16 + 4);
        let decoded = parse(&w.bytes).expect("selection outline decode");
        assert_eq!(decoded, CommandBatch::from(vec![cmd]));
        for end in 1..w.bytes.len() {
            assert!(parse(&w.bytes[..end]).is_err(), "truncated at {end}");
        }
    }
}
