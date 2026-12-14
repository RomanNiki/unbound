//! Host-side overlay hook for embedding a native Rust Editor GUI inside `unbound-app`
//! without coupling `unbound-app` itself to any UI toolkit crate.

use winit::{event::WindowEvent, window::Window};

/// Input and viewport sizing instructions returned by an [`EditorOverlay`] before each
/// engine frame runs.
#[derive(Clone, Copy, Debug)]
pub struct OverlayViewportRouting {
    /// Active viewport rectangle in physical window pixels `[min_x, min_y, width, height]`.
    pub viewport_rect_px: Option<[f32; 4]>,
    /// Desired engine render buffer size in physical pixels `(width, height)`.
    pub viewport_size_px: (u32, u32),
    /// Whether pointer position and mouse buttons should reach the engine this frame.
    pub pass_pointer_to_engine: bool,
    /// Whether keyboard events should reach the engine this frame.
    pub pass_keyboard_to_engine: bool,
    /// Whether scroll wheel events should reach the engine this frame.
    pub pass_scroll_to_engine: bool,
    /// Whether this frame's engine input is owned by the Editor Scene View (e.g. hovering,
    /// dragging, or focusing the Scene tab during Play Mode) rather than the playing Game.
    pub scene_view_input: bool,
    /// Set by the overlay when the user chooses File -> Exit or closes the editor cleanly.
    pub quit_requested: bool,
    /// Optional swapchain VSync override for the Editor window (`Some(true)` = VSync on,
    /// `Some(false)` = VSync off / uncapped, `None` = follow `QualitySettings.vSyncCount`).
    pub vsync_override: Option<bool>,
}

impl Default for OverlayViewportRouting {
    fn default() -> Self {
        Self {
            viewport_rect_px: None,
            viewport_size_px: (1280, 720),
            pass_pointer_to_engine: false,
            pass_keyboard_to_engine: false,
            pass_scroll_to_engine: false,
            scene_view_input: false,
            quit_requested: false,
            vsync_override: None,
        }
    }
}

pub use unbound_render::RenderStats;

/// GPU surface & frame metadata supplied to [`EditorOverlay::render`].
pub struct OverlayRenderContext<'a> {
    pub window: &'a Window,
    pub device: &'a wgpu::Device,
    pub queue: &'a wgpu::Queue,
    pub target_view: &'a wgpu::TextureView,
    pub target_size: (u32, u32),
    pub target_format: wgpu::TextureFormat,
    pub has_engine_frame: bool,
    pub engine_frame_size: (u32, u32),
    pub engine_frame_id: u64,
    pub engine_frame_is_scene_view: bool,
    pub has_scene_frame: bool,
    pub scene_frame_size: (u32, u32),
    pub scene_frame_id: u64,
    pub has_game_frame: bool,
    pub game_frame_size: (u32, u32),
    pub game_frame_id: u64,
    pub render_stats: RenderStats,
    pub game_render_stats: RenderStats,
    pub cursor_locked: bool,
}

/// Helper passed to [`EditorOverlay::render`] so the UI can blit the engine's latest
/// rendered 3D/2D frame (with exact gamma/sRGB and Y-flip handling) into its own offscreen
/// `wgpu::Texture` registered with the UI renderer.
pub trait ViewportBlitter {
    fn blit_latest_frame(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) -> bool;

    fn blit_scene_frame(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) -> bool {
        self.blit_latest_frame(encoder, target_view, target_size, target_format)
    }

    fn blit_game_frame(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) -> bool {
        self.blit_latest_frame(encoder, target_view, target_size, target_format)
    }

    /// Blits the latest published native GPU asset preview texture (`Texture2D` or offscreen
    /// `RenderTexture`) directly into `target_view` with zero CPU pixel readback.
    /// `channel_mask`: `0 = RGBA (checkerboard)`, `1 = RGB`, `2 = R`, `3 = G`, `4 = B`, `5 = A`.
    /// Returns `Some((tex_width, tex_height, mip_count))` on success.
    #[allow(clippy::too_many_arguments)]
    fn blit_preview_texture(
        &mut self,
        _encoder: &mut wgpu::CommandEncoder,
        _target_view: &wgpu::TextureView,
        _target_size: (u32, u32),
        _target_format: wgpu::TextureFormat,
        _expected_handle: u64,
        _channel_mask: u8,
        _mip_level: u32,
    ) -> Option<(u32, u32, u32)> {
        None
    }

    /// Blits a published native GPU thumbnail texture matching `expected_handle` directly into
    /// `target_view` (zero CPU readback, isolated from Inspector preview).
    /// Returns `Some((tex_width, tex_height))` on success.
    fn blit_thumbnail_texture(
        &mut self,
        _encoder: &mut wgpu::CommandEncoder,
        _target_view: &wgpu::TextureView,
        _target_size: (u32, u32),
        _target_format: wgpu::TextureFormat,
        _expected_handle: u64,
    ) -> Option<(u32, u32)> {
        None
    }
}

/// Native GPU overlay rendered over (and embedding) the engine's live viewport.
pub trait EditorOverlay: 'static {
    fn init(
        &mut self,
        window: &Window,
        device: &wgpu::Device,
        queue: &wgpu::Queue,
        surface_format: wgpu::TextureFormat,
    );

    /// Forward every winit `WindowEvent` to the overlay. Returns `true` if the overlay consumed
    /// the event exclusively (e.g. typing in an inspector field or clicking a panel widget).
    fn on_window_event(&mut self, window: &Window, event: &WindowEvent) -> bool;

    /// Optional initial swapchain VSync override used when the host surface is first created
    /// (before the first [`viewport_routing`] call). Defaults to `None` (follow runtime setting).
    fn initial_vsync_override(&self) -> Option<bool> {
        None
    }

    /// Returns viewport size and input routing for the upcoming engine frame.
    fn viewport_routing(&mut self, window: &Window) -> OverlayViewportRouting;

    /// Records and submits the GPU UI pass targeting `ctx.target_view`.
    fn render(&mut self, ctx: &OverlayRenderContext<'_>, blitter: &mut dyn ViewportBlitter);

    fn on_resize(&mut self, width: u32, height: u32);

    fn shutdown(&mut self) {}
}
