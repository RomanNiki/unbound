//! Desktop windowed presentation shell over [`unbound_render`]. The shared `wgpu` renderer
//! lives in `crates/unbound-render`; this module adds desktop `winit::Window` presentation,
//! [`EditorOverlay`] compositing, and offscreen [`WindowCaptures`].
#[cfg(target_os = "macos")]
pub use unbound_render::metal_pso_cache;
pub use unbound_render::surface::PresentMode;
pub use unbound_render::{
    async_shader, async_shader_config, compiled, device, dots, executor, gl_interop, mipmaps,
    pipelines, resources, vulkan_pipeline_cache,
};

use crate::backend::GpuBackend;
use anyhow::Context;
use executor::{Presented, PublishedPreviewTexture};
use pipelines::Pipelines;
use std::{
    path::PathBuf,
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};

#[cfg(test)]
pub(crate) fn gpu_test_lock() -> std::sync::MutexGuard<'static, ()> {
    static LOCK: Mutex<()> = Mutex::new(());
    LOCK.lock().unwrap_or_else(|e| e.into_inner())
}

enum CaptureTarget {
    Png {
        path: PathBuf,
        written: Box<dyn FnOnce() + Send>,
    },
    Rgba {
        done: Box<dyn FnOnce(Option<(u32, u32, Vec<u8>)>) + Send>,
    },
}

/// A capture of the window's image ([`WindowCaptures`]).
struct WindowCapture {
    /// The frame captured: the latest complete one when it was asked for (none before the
    /// first: the window then shows black).
    frame: Option<Presented>,
    target: CaptureTarget,
}

/// Captures of the window's image asked for by the frame driver: each is the latest complete frame
/// when it is asked for, as the window shows it (its size and image format, the fixed Game
/// view's rectangle), drawn apart from the window. A window macOS reports covered gets no image
/// of its own to read (no surface texture is acquired while it is occluded), so a capture of the
/// window's own image would be black there.
#[derive(Clone)]
pub struct WindowCaptures {
    backend: Arc<GpuBackend>,
    pending: Arc<Mutex<Vec<WindowCapture>>>,
    /// The latest complete frame (the executor's `Presented`).
    latest: Arc<Mutex<Option<Presented>>>,
    /// Latest complete Editor Scene View frame (when running with an editor overlay).
    latest_scene: Arc<Mutex<Option<Presented>>>,
    /// Latest complete Game View frame (when running with an editor overlay).
    latest_game: Arc<Mutex<Option<Presented>>>,
    /// Latest published native GPU asset preview texture (zero CPU readback).
    latest_preview: Arc<Mutex<Option<PublishedPreviewTexture>>>,
    /// Recently published native GPU thumbnail textures for the Project Browser (zero CPU readback).
    latest_thumbnails: Arc<Mutex<Vec<PublishedPreviewTexture>>>,
}

impl WindowCaptures {
    fn new(backend: Arc<GpuBackend>) -> Self {
        Self {
            backend,
            pending: Arc::new(Mutex::new(Vec::new())),
            latest: Arc::new(Mutex::new(None)),
            latest_scene: Arc::new(Mutex::new(None)),
            latest_game: Arc::new(Mutex::new(None)),
            latest_preview: Arc::new(Mutex::new(None)),
            latest_thumbnails: Arc::new(Mutex::new(Vec::new())),
        }
    }

    /// Asks for the image of the latest complete frame as a PNG file at `path`; `written` is
    /// called once it is written or has failed. Flushes the render thread first so the captured
    /// frame matches the exact frame just submitted by the game thread.
    pub fn request(&self, path: PathBuf, written: impl FnOnce() + Send + 'static) {
        self.backend.flush();
        let frame = self.latest.lock().unwrap().clone();
        self.pending.lock().unwrap().push(WindowCapture {
            frame,
            target: CaptureTarget::Png {
                path,
                written: Box::new(written),
            },
        });
    }

    /// Asks for the image of the latest complete frame as top-row-first opaque RGBA8 bytes (for
    /// remote streaming). Does not stall the game thread with a backend flush.
    pub fn request_rgba(&self, done: impl FnOnce(Option<(u32, u32, Vec<u8>)>) + Send + 'static) {
        let frame = self.latest.lock().unwrap().clone();
        self.pending.lock().unwrap().push(WindowCapture {
            frame,
            target: CaptureTarget::Rgba {
                done: Box::new(done),
            },
        });
    }
}

/// Installs [`executor::UnityRenderer`] on `backend` using `resources`, publishing GPU capabilities
/// and returning the shared latest-frame handle and [`WindowCaptures`] queue for [`Presenter`].
pub fn install_renderer(
    resources: &device::RenderResources,
    backend: &Arc<GpuBackend>,
    shader_roots: &[PathBuf],
    shader_compiler: Option<unbound_shaders::Settings>,
    metal_packed_measured: bool,
) -> WindowCaptures {
    install_renderer_with_precompiled(
        resources,
        backend,
        shader_roots,
        shader_compiler,
        None,
        metal_packed_measured,
    )
}

/// Like [`install_renderer`], attaching an optional host-precompiled `shaders.ushader` index for
/// standalone players with zero runtime shader compilation.
pub fn install_renderer_with_precompiled(
    resources: &device::RenderResources,
    backend: &Arc<GpuBackend>,
    shader_roots: &[PathBuf],
    shader_compiler: Option<unbound_shaders::Settings>,
    precompiled: Option<Arc<unbound_shaders::bundle::PrecompiledShaderIndex>>,
    metal_packed_measured: bool,
) -> WindowCaptures {
    let captures = WindowCaptures::new(backend.clone());
    #[cfg(target_os = "macos")]
    executor::set_render_buffer_texture_resolver(|handle, which| {
        unbound_runtime::state::backend().render_buffer_texture(handle, which)
    });
    let caps = unbound_render::install_unity_renderer_with_editor_slots(
        resources,
        backend,
        shader_roots,
        shader_compiler,
        precompiled,
        captures.latest.clone(),
        Some((captures.latest_scene.clone(), captures.latest_game.clone())),
        Some(captures.latest_preview.clone()),
        Some(captures.latest_thumbnails.clone()),
        metal_packed_measured,
    );
    unbound_runtime::state::set_gpu_bc7(caps.bc7);
    unbound_runtime::state::set_gpu_shader_caps(
        caps.geometry_shaders,
        caps.tessellation_shaders,
        caps.conservative_raster,
        caps.max_color_targets,
        caps.msaa_sample_mask,
    );
    captures
}

/// Reusable GPU resources for one in-flight window capture (`--remote`, `--screenshot`,
/// `--snapshot`). Owned exclusively by one capture from submission until the capture worker
/// unmaps the staging buffer and returns it to `Presenter::capture_pool`.
struct CaptureResources {
    width: u32,
    height: u32,
    format: wgpu::TextureFormat,
    row_bytes: u32,
    texture: wgpu::Texture,
    texture_view: wgpu::TextureView,
    buffer: wgpu::Buffer,
    params: wgpu::Buffer,
}

struct CaptureJob {
    result: Result<(), wgpu::BufferAsyncError>,
    resources: CaptureResources,
    target: CaptureTarget,
    pool: Arc<Mutex<Vec<CaptureResources>>>,
}

/// Maximum number of idle [`CaptureResources`] retained for reuse across frames.
const MAX_POOLED_CAPTURES: usize = 2;

/// Fallback interval before retrying an unsynchronized surface present when a previously presented
/// Metal drawable's completion callback has not fired yet (e.g. display sleep/wake transition).
const UNPRESENTED_WATCHDOG: Duration = Duration::from_millis(100);

/// Per-secondary-window swapchain surface sharing the main [`Presenter`]'s `wgpu::Device`,
/// `wgpu::Queue`, blit pipelines, and capture buffers (never creates a second GPU device).
pub struct SecondaryWindowSurface {
    surface: wgpu::Surface<'static>,
    config: wgpu::SurfaceConfiguration,
    overlay_format: wgpu::TextureFormat,
    present_mode: PresentMode,
    surface_dirty: bool,
    needs_initial_present: bool,
    last_present_attempt: Option<Instant>,
}

impl SecondaryWindowSurface {
    pub fn overlay_format(&self) -> wgpu::TextureFormat {
        self.overlay_format
    }

    pub fn resize(&mut self, width: u32, height: u32) {
        if width == 0 || height == 0 {
            return;
        }
        if self.config.width != width || self.config.height != height {
            self.config.width = width;
            self.config.height = height;
            self.surface_dirty = true;
        }
    }

    pub fn set_present_mode(&mut self, adapter: &wgpu::Adapter, mode: PresentMode) {
        if self.present_mode == mode {
            return;
        }
        self.present_mode = mode;
        let caps = self.surface.get_capabilities(adapter);
        self.config.present_mode = resolve_present_mode(mode, &caps.present_modes);
        self.surface_dirty = true;
    }

    /// Whether this secondary swapchain synchronizes presentation to display VBlank
    /// (`Fifo` or `FifoRelaxed`).
    pub fn is_hardware_vsync_active(&self) -> bool {
        present_mode_uses_hardware_vsync(self.config.present_mode)
    }

    pub fn on_occluded(&mut self, occluded: bool) {
        if !occluded {
            self.last_present_attempt = None;
            self.needs_initial_present = true;
        }
    }

    fn unpresented_drawables(&self) -> u32 {
        #[cfg(target_os = "macos")]
        {
            // SAFETY: Read-only query of the Metal surface's atomic unpresented-drawable count.
            unsafe { self.surface.as_hal::<wgpu::hal::api::Metal>() }
                .map_or(0, |surface| surface.unpresented_drawables())
        }
        #[cfg(not(target_os = "macos"))]
        {
            0
        }
    }

    fn acquire_surface_texture(&mut self, device: &wgpu::Device) -> Option<wgpu::SurfaceTexture> {
        match self.surface.get_current_texture() {
            wgpu::CurrentSurfaceTexture::Success(frame)
            | wgpu::CurrentSurfaceTexture::Suboptimal(frame) => Some(frame),
            wgpu::CurrentSurfaceTexture::Outdated | wgpu::CurrentSurfaceTexture::Lost => {
                self.surface.configure(device, &self.config);
                match self.surface.get_current_texture() {
                    wgpu::CurrentSurfaceTexture::Success(frame)
                    | wgpu::CurrentSurfaceTexture::Suboptimal(frame) => Some(frame),
                    other => {
                        tracing::warn!(
                            "couldn't acquire secondary swap chain texture after reconfiguring: {other:?}"
                        );
                        None
                    }
                }
            }
            wgpu::CurrentSurfaceTexture::Occluded => None,
            wgpu::CurrentSurfaceTexture::Timeout => {
                tracing::trace!("timed out acquiring secondary swap chain texture");
                None
            }
            other => {
                tracing::error!("couldn't acquire secondary swap chain texture: {other:?}");
                None
            }
        }
    }
}

/// Shows the latest complete frame on the window's `wgpu::Surface` and fulfills offscreen window
/// captures.
pub struct Presenter {
    adapter: wgpu::Adapter,
    device: wgpu::Device,
    queue: wgpu::Queue,
    surface: wgpu::Surface<'static>,
    config: wgpu::SurfaceConfiguration,
    view_format: wgpu::TextureFormat,
    overlay_format: wgpu::TextureFormat,
    present_mode: PresentMode,
    surface_dirty: bool,
    /// On Wayland, windows must present at least once before they are shown.
    needs_initial_present: bool,
    /// Sequence number of `Presented::frame` last submitted to the window surface.
    last_presented_frame: Option<u64>,
    /// Timestamp of the last surface present attempt (for `AutoNoVsync` watchdog recovery).
    last_present_attempt: Option<Instant>,
    captures: WindowCaptures,
    capture_scratch: Vec<WindowCapture>,
    capture_pool: Arc<Mutex<Vec<CaptureResources>>>,
    capture_worker: Option<std::sync::mpsc::Sender<CaptureJob>>,
    pipeline_cache: Option<Arc<vulkan_pipeline_cache::VulkanPipelineCache>>,
    pipelines: Pipelines,
    sampler: wgpu::Sampler,
    /// Per output kind (non-sRGB, sRGB): the present mode parameters.
    params: [Option<wgpu::Buffer>; 2],
    /// Last uploaded `present_mode` bits per output kind so steady-state frames skip `write_buffer`.
    params_bits: [Option<[u32; 4]>; 2],
    /// Cached present bind groups indexed by screen ring slot so steady-state frames skip allocation.
    present_groups: [Option<(wgpu::TextureView, wgpu::Buffer, wgpu::BindGroup)>; 3],
    /// Reusable uniform buffer & cached bind group for Editor Asset Preview GPU blits.
    preview_params: Option<wgpu::Buffer>,
    preview_params_bits: Option<[u32; 4]>,
    preview_bind_group: Option<(u64, u64, u32, wgpu::BindGroup)>,
    /// Per-(gamma_source, srgb_target, top_down, alpha_only_r8) immutable uniform buffers for
    /// thumbnail blits so multiple thumbnail blits + Inspector preview in one encoder never
    /// clobber each other.
    thumbnail_params: [Option<wgpu::Buffer>; 16],
    /// Per-(gamma_source, srgb_target, top_down, alpha_only_r8, channel_mask) immutable uniform
    /// buffers for published custom-window texture blits (`16 * 7 = 112` combinations).
    published_params: [Option<wgpu::Buffer>; 112],
}

impl Drop for Presenter {
    fn drop(&mut self) {
        #[cfg(target_os = "macos")]
        metal_pso_cache::flush_device(&self.device);
        if let Some(cache) = self.pipeline_cache.as_ref() {
            cache.flush_shutdown();
        }
    }
}

impl Presenter {
    pub fn new(
        window: Arc<winit::window::Window>,
        resources: &device::RenderResources,
        captures: WindowCaptures,
        physical_size: (u32, u32),
        present_mode: PresentMode,
    ) -> anyhow::Result<Self> {
        let surface = resources
            .instance
            .create_surface(window)
            .context("creating wgpu window surface")?;
        let caps = surface.get_capabilities(&resources.adapter);
        let format = select_surface_format(&caps.formats)?;
        let (view_format, overlay_format) =
            surface_views(format, resources.adapter.get_downlevel_capabilities().flags);
        let view_formats = [view_format, overlay_format]
            .into_iter()
            .filter(|f| *f != format)
            .collect();
        let wgpu_present_mode = resolve_present_mode(present_mode, &caps.present_modes);
        tracing::debug!(
            ?present_mode,
            ?wgpu_present_mode,
            supported = ?caps.present_modes,
            "configured initial window surface present mode"
        );
        let config = wgpu::SurfaceConfiguration {
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT,
            format,
            width: physical_size.0.max(1),
            height: physical_size.1.max(1),
            present_mode: wgpu_present_mode,
            desired_maximum_frame_latency: 2,
            alpha_mode: wgpu::CompositeAlphaMode::Auto,
            view_formats,
            color_space: wgpu::SurfaceColorSpace::Auto,
        };
        surface.configure(&resources.device, &config);
        let sampler = resources.device.create_sampler(&wgpu::SamplerDescriptor {
            label: Some("unbound present"),
            mag_filter: wgpu::FilterMode::Linear,
            min_filter: wgpu::FilterMode::Linear,
            ..Default::default()
        });
        let pipelines = Pipelines::new(&resources.device, resources.pipeline_cache.clone());
        Ok(Self {
            adapter: resources.adapter.clone(),
            device: resources.device.clone(),
            queue: resources.queue.clone(),
            surface,
            config,
            view_format,
            overlay_format,
            present_mode,
            surface_dirty: false,
            needs_initial_present: true,
            last_presented_frame: None,
            last_present_attempt: None,
            captures,
            capture_scratch: Vec::new(),
            capture_pool: Arc::new(Mutex::new(Vec::new())),
            capture_worker: None,
            pipeline_cache: resources.pipeline_cache.clone(),
            pipelines,
            sampler,
            params: [None, None],
            params_bits: [None, None],
            present_groups: [None, None, None],
            preview_params: None,
            preview_params_bits: None,
            preview_bind_group: None,
            thumbnail_params: std::array::from_fn(|_| None),
            published_params: std::array::from_fn(|_| None),
        })
    }

    fn acquire_capture_resources(
        &self,
        width: u32,
        height: u32,
        format: wgpu::TextureFormat,
    ) -> CaptureResources {
        if let Ok(mut pool) = self.capture_pool.lock() {
            pool.retain(|res| res.width == width && res.height == height && res.format == format);
            if let Some(res) = pool.pop() {
                return res;
            }
        }
        let extent = wgpu::Extent3d {
            width,
            height,
            depth_or_array_layers: 1,
        };
        let texture = self.device.create_texture(&wgpu::TextureDescriptor {
            label: Some("unbound window capture"),
            size: extent,
            mip_level_count: 1,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format,
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
            view_formats: &[],
        });
        let texture_view = texture.create_view(&wgpu::TextureViewDescriptor::default());
        let row_bytes = (width * 4).next_multiple_of(wgpu::COPY_BYTES_PER_ROW_ALIGNMENT);
        let buffer = self.device.create_buffer(&wgpu::BufferDescriptor {
            label: Some("unbound window capture"),
            size: u64::from(row_bytes) * u64::from(height),
            usage: wgpu::BufferUsages::MAP_READ | wgpu::BufferUsages::COPY_DST,
            mapped_at_creation: false,
        });
        let params = present_params(&self.device);
        CaptureResources {
            width,
            height,
            format,
            row_bytes,
            texture,
            texture_view,
            buffer,
            params,
        }
    }

    fn capture_worker(&mut self) -> std::sync::mpsc::Sender<CaptureJob> {
        self.capture_worker
            .get_or_insert_with(|| {
                let (tx, rx) = std::sync::mpsc::channel::<CaptureJob>();
                std::thread::Builder::new()
                    .name("unbound-capture".into())
                    .spawn(move || {
                        while let Ok(job) = rx.recv() {
                            process_capture_job(job);
                        }
                    })
                    .expect("failed to spawn unbound-capture worker thread");
                tx
            })
            .clone()
    }

    pub fn resize(&mut self, width: u32, height: u32) {
        if width == 0 || height == 0 {
            return;
        }
        if self.config.width != width || self.config.height != height {
            self.config.width = width;
            self.config.height = height;
            self.surface_dirty = true;
            self.last_presented_frame = None;
        }
    }

    pub fn set_present_mode(&mut self, mode: PresentMode) {
        if self.present_mode == mode {
            return;
        }
        self.present_mode = mode;
        let caps = self.surface.get_capabilities(&self.adapter);
        self.config.present_mode = resolve_present_mode(mode, &caps.present_modes);
        tracing::debug!(
            present_mode = ?mode,
            wgpu_present_mode = ?self.config.present_mode,
            supported = ?caps.present_modes,
            "updated window surface present mode"
        );
        self.surface_dirty = true;
        self.last_presented_frame = None;
    }

    /// Whether the active swapchain configuration synchronizes presentation to display VBlank
    /// (`Fifo` or `FifoRelaxed`), so 1x display-refresh pacing is owned by the swapchain.
    pub fn is_hardware_vsync_active(&self) -> bool {
        present_mode_uses_hardware_vsync(self.config.present_mode)
    }

    /// Notifies the presenter of host window occlusion transitions so an un-occluded window
    /// repaints immediately even if the game is paused on an unchanged frame or a prior
    /// pre-occlusion present attempt refreshed the watchdog timer.
    pub fn on_occluded(&mut self, occluded: bool) {
        if !occluded {
            self.last_presented_frame = None;
            self.last_present_attempt = None;
        }
    }

    fn unpresented_drawables(&self) -> u32 {
        #[cfg(target_os = "macos")]
        {
            // SAFETY: Read-only query of the Metal surface's atomic unpresented-drawable count.
            unsafe { self.surface.as_hal::<wgpu::hal::api::Metal>() }
                .map_or(0, |surface| surface.unpresented_drawables())
        }
        #[cfg(not(target_os = "macos"))]
        {
            0
        }
    }

    pub fn device(&self) -> &wgpu::Device {
        &self.device
    }

    pub fn queue(&self) -> &wgpu::Queue {
        &self.queue
    }

    pub fn view_format(&self) -> wgpu::TextureFormat {
        self.view_format
    }

    /// Non-sRGB surface view format preferred by `egui_wgpu` so UI colors and already-gamma-encoded
    /// viewport blits present with exact 1:1 sRGB values and no double-gamma washout.
    pub fn overlay_format(&self) -> wgpu::TextureFormat {
        self.overlay_format
    }

    /// Creates a secondary window swapchain surface sharing this presenter's `wgpu::Device`,
    /// `wgpu::Queue`, and blit resources.
    pub fn create_secondary_surface(
        &self,
        instance: &wgpu::Instance,
        window: Arc<winit::window::Window>,
        physical_size: (u32, u32),
    ) -> anyhow::Result<SecondaryWindowSurface> {
        let surface = instance
            .create_surface(window)
            .context("creating secondary wgpu window surface")?;
        let caps = surface.get_capabilities(&self.adapter);
        // Require a surface format whose overlay view format matches the main presenter so all
        // OS windows share the exact same `egui_wgpu::Renderer` pipeline without format mismatches.
        let downlevel = self.adapter.get_downlevel_capabilities().flags;
        let format = caps
            .formats
            .iter()
            .copied()
            .find(|&f| surface_views(f, downlevel).1 == self.overlay_format)
            .ok_or_else(|| {
                anyhow::anyhow!(
                    "secondary window surface has no format compatible with main overlay format {:?} (available: {:?})",
                    self.overlay_format,
                    caps.formats
                )
            })?;
        let (view_format, overlay_format) = surface_views(format, downlevel);
        let view_formats = [view_format, overlay_format]
            .into_iter()
            .filter(|f| *f != format)
            .collect();
        let present_mode = self.present_mode;
        let wgpu_present_mode = resolve_present_mode(present_mode, &caps.present_modes);
        let config = wgpu::SurfaceConfiguration {
            usage: wgpu::TextureUsages::RENDER_ATTACHMENT,
            format,
            width: physical_size.0.max(1),
            height: physical_size.1.max(1),
            present_mode: wgpu_present_mode,
            desired_maximum_frame_latency: 2,
            alpha_mode: wgpu::CompositeAlphaMode::Auto,
            view_formats,
            color_space: wgpu::SurfaceColorSpace::Auto,
        };
        surface.configure(&self.device, &config);
        Ok(SecondaryWindowSurface {
            surface,
            config,
            overlay_format,
            present_mode,
            surface_dirty: false,
            needs_initial_present: true,
            last_present_attempt: None,
        })
    }

    /// Updates a secondary window surface's present mode against this presenter's adapter.
    pub fn set_secondary_present_mode(
        &self,
        surface: &mut SecondaryWindowSurface,
        mode: PresentMode,
    ) {
        surface.set_present_mode(&self.adapter, mode);
    }

    /// Blits a presented engine frame into an arbitrary render target view with exact color-space
    /// and Y-orientation conversion, reusing cached present pipelines, params, and bind groups.
    fn blit_presented_into(
        &mut self,
        frame: &Presented,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) {
        let pipeline = self.pipelines.blit(&self.device, target_format);
        let srgb = target_format.is_srgb();
        let srgb_idx = usize::from(srgb);
        let params = self.params[srgb_idx]
            .get_or_insert_with(|| present_params(&self.device))
            .clone();
        let mode = present_mode(frame, srgb);
        let bits = mode.map(f32::to_bits);
        if self.params_bits[srgb_idx] != Some(bits) {
            self.queue
                .write_buffer(&params, 0, bytemuck::cast_slice(&mode));
            self.params_bits[srgb_idx] = Some(bits);
        }
        let slot_idx = frame.slot % self.present_groups.len();
        let bind_group = match &self.present_groups[slot_idx] {
            Some((cached_view, cached_params, bg))
                if *cached_view == frame.color && *cached_params == params =>
            {
                bg.clone()
            }
            _ => {
                let bg = present_bind_group(self, frame, &params);
                self.present_groups[slot_idx] =
                    Some((frame.color.clone(), params.clone(), bg.clone()));
                bg
            }
        };
        let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("unbound editor viewport blit"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: target_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        draw_present(
            &mut pass,
            (&pipeline, &bind_group),
            target_size,
            frame.size,
            false,
        );
    }

    #[allow(clippy::too_many_arguments)]
    fn blit_preview_texture_into(
        &mut self,
        preview: &PublishedPreviewTexture,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
        channel_mask: u8,
        mip_level: u32,
    ) -> Option<(u32, u32, u32)> {
        let fmt = preview.texture.format();
        if !matches!(
            fmt.sample_type(None, Some(self.device.features())),
            Some(wgpu::TextureSampleType::Float { filterable: true })
        ) {
            return None;
        }
        let mip = mip_level.min(preview.mip_count.saturating_sub(1));
        let pipeline = self.pipelines.blit(&self.device, target_format);
        let params = self
            .preview_params
            .get_or_insert_with(|| present_params(&self.device))
            .clone();
        let alpha_only_r8 = preview.alpha_only && fmt == wgpu::TextureFormat::R8Unorm;
        let mode = published_blit_shader_mode(
            preview.gamma_source,
            target_format.is_srgb(),
            preview.top_down,
            alpha_only_r8,
            channel_mask,
        );
        let bits = mode.map(f32::to_bits);
        if self.preview_params_bits != Some(bits) {
            self.queue
                .write_buffer(&params, 0, bytemuck::cast_slice(&mode));
            self.preview_params_bits = Some(bits);
        }
        let bind_group = match &self.preview_bind_group {
            Some((h, g, m, bg))
                if *h == preview.handle && *g == preview.generation && *m == mip =>
            {
                bg.clone()
            }
            _ => {
                let view = preview.texture.create_view(&wgpu::TextureViewDescriptor {
                    label: Some("unbound editor preview view"),
                    dimension: Some(wgpu::TextureViewDimension::D2),
                    base_mip_level: mip,
                    mip_level_count: Some(1),
                    base_array_layer: 0,
                    array_layer_count: Some(1),
                    ..Default::default()
                });
                let bg = self.device.create_bind_group(&wgpu::BindGroupDescriptor {
                    label: Some("unbound editor preview blit"),
                    layout: &self.pipelines.blit_layout,
                    entries: &[
                        wgpu::BindGroupEntry {
                            binding: 0,
                            resource: wgpu::BindingResource::TextureView(&view),
                        },
                        wgpu::BindGroupEntry {
                            binding: 1,
                            resource: wgpu::BindingResource::Sampler(&self.sampler),
                        },
                        wgpu::BindGroupEntry {
                            binding: 2,
                            resource: params.as_entire_binding(),
                        },
                    ],
                });
                self.preview_bind_group =
                    Some((preview.handle, preview.generation, mip, bg.clone()));
                bg
            }
        };
        let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("unbound editor asset preview blit"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: target_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color {
                        r: 0.14,
                        g: 0.14,
                        b: 0.15,
                        a: 1.0,
                    }),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        // For 2D texture previews, blit full-bleed into `target_size` so the UI canvas performs
        // the single aspect-ratio fit without double-letterboxing; for 3D offscreen RenderTextures,
        // preserve the rendered texture's own dimensions.
        let present_src = if preview.is_render_target {
            (preview.width.max(1), preview.height.max(1))
        } else {
            target_size
        };
        draw_present(
            &mut pass,
            (&pipeline, &bind_group),
            target_size,
            present_src,
            false,
        );
        Some((preview.width, preview.height, preview.mip_count))
    }

    fn blit_thumbnail_texture_into(
        &mut self,
        thumb: &PublishedPreviewTexture,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) -> Option<(u32, u32)> {
        let fmt = thumb.texture.format();
        if !matches!(
            fmt.sample_type(None, Some(self.device.features())),
            Some(wgpu::TextureSampleType::Float { filterable: true })
        ) {
            return None;
        }
        let pipeline = self.pipelines.blit(&self.device, target_format);
        let alpha_only_r8 = thumb.alpha_only && fmt == wgpu::TextureFormat::R8Unorm;
        let idx = usize::from(thumb.gamma_source)
            | (usize::from(target_format.is_srgb()) << 1)
            | (usize::from(thumb.top_down) << 2)
            | (usize::from(alpha_only_r8) << 3);
        let params = self.thumbnail_params[idx]
            .get_or_insert_with(|| {
                let buf = present_params(&self.device);
                let mode = published_blit_shader_mode(
                    thumb.gamma_source,
                    target_format.is_srgb(),
                    thumb.top_down,
                    alpha_only_r8,
                    0, // RGBA over subtle checkerboard
                );
                self.queue
                    .write_buffer(&buf, 0, bytemuck::cast_slice(&mode));
                buf
            })
            .clone();
        let view = thumb.texture.create_view(&wgpu::TextureViewDescriptor {
            label: Some("unbound editor thumbnail view"),
            dimension: Some(wgpu::TextureViewDimension::D2),
            base_mip_level: 0,
            mip_level_count: Some(1),
            base_array_layer: 0,
            array_layer_count: Some(1),
            ..Default::default()
        });
        let bind_group = self.device.create_bind_group(&wgpu::BindGroupDescriptor {
            label: Some("unbound editor thumbnail blit"),
            layout: &self.pipelines.blit_layout,
            entries: &[
                wgpu::BindGroupEntry {
                    binding: 0,
                    resource: wgpu::BindingResource::TextureView(&view),
                },
                wgpu::BindGroupEntry {
                    binding: 1,
                    resource: wgpu::BindingResource::Sampler(&self.sampler),
                },
                wgpu::BindGroupEntry {
                    binding: 2,
                    resource: params.as_entire_binding(),
                },
            ],
        });
        let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("unbound editor thumbnail blit"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: target_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color {
                        r: 0.14,
                        g: 0.14,
                        b: 0.15,
                        a: 1.0,
                    }),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        let present_src = if thumb.is_render_target {
            (thumb.width.max(1), thumb.height.max(1))
        } else {
            target_size
        };
        draw_present(
            &mut pass,
            (&pipeline, &bind_group),
            target_size,
            present_src,
            false,
        );
        Some((thumb.width, thumb.height))
    }

    #[allow(clippy::too_many_arguments)]
    fn capture_overlay_png_with(
        &mut self,
        window: &winit::window::Window,
        width: u32,
        height: u32,
        format: wgpu::TextureFormat,
        path: &std::path::Path,
        frame: Option<&Presented>,
        scene_frame: Option<&Presented>,
        game_frame: Option<&Presented>,
        preview_tex: Option<&PublishedPreviewTexture>,
        thumbnail_texs: &[PublishedPreviewTexture],
        render_stats: crate::overlay::RenderStats,
        game_render_stats: crate::overlay::RenderStats,
        cursor_locked: bool,
        render_fn: impl FnOnce(
            &crate::overlay::OverlayRenderContext<'_>,
            &mut dyn crate::overlay::ViewportBlitter,
        ),
    ) {
        let device = self.device.clone();
        let queue = self.queue.clone();
        let resources = self.acquire_capture_resources(width, height, format);
        let ctx = crate::overlay::OverlayRenderContext {
            window,
            device: &device,
            queue: &queue,
            target_view: &resources.texture_view,
            target_size: (width, height),
            target_format: format,
            has_engine_frame: frame.is_some(),
            engine_frame_size: frame.map_or((0, 0), |f| f.size),
            engine_frame_id: frame.map_or(0, |f| f.frame),
            engine_frame_is_scene_view: frame.is_some_and(|f| f.is_scene_view),
            has_scene_frame: scene_frame.is_some(),
            scene_frame_size: scene_frame.map_or((0, 0), |f| f.size),
            scene_frame_id: scene_frame.map_or(0, |f| f.frame),
            has_game_frame: game_frame.is_some(),
            game_frame_size: game_frame.map_or((0, 0), |f| f.size),
            game_frame_id: game_frame.map_or(0, |f| f.frame),
            render_stats,
            game_render_stats,
            cursor_locked,
        };
        {
            let mut blitter = PresenterViewportBlitter {
                presenter: self,
                frame,
                scene_frame,
                game_frame,
                preview_tex,
                thumbnail_texs,
            };
            render_fn(&ctx, &mut blitter);
        }
        let extent = wgpu::Extent3d {
            width,
            height,
            depth_or_array_layers: 1,
        };
        let mut copy_enc = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
            label: Some("unbound editor overlay capture"),
        });
        copy_enc.copy_texture_to_buffer(
            wgpu::TexelCopyTextureInfo {
                texture: &resources.texture,
                mip_level: 0,
                origin: wgpu::Origin3d::ZERO,
                aspect: wgpu::TextureAspect::All,
            },
            wgpu::TexelCopyBufferInfo {
                buffer: &resources.buffer,
                layout: wgpu::TexelCopyBufferLayout {
                    offset: 0,
                    bytes_per_row: Some(resources.row_bytes),
                    rows_per_image: Some(height),
                },
            },
            extent,
        );
        queue.submit([copy_enc.finish()]);
        let (tx, rx) = std::sync::mpsc::sync_channel(1);
        resources
            .buffer
            .slice(..)
            .map_async(wgpu::MapMode::Read, move |res| {
                let _ = tx.send(res);
            });
        let _ = device.poll(wgpu::PollType::wait_indefinitely());
        if let Ok(Ok(())) = rx.recv() {
            if let Ok(mapped) = resources.buffer.slice(..).get_mapped_range() {
                if let Ok(rgba) = rgba_rows(&mapped, width, height, resources.row_bytes, format) {
                    if let Some(parent) = path.parent() {
                        let _ = std::fs::create_dir_all(parent);
                    }
                    if let Err(err) = image::save_buffer(
                        path,
                        &rgba,
                        width,
                        height,
                        image::ExtendedColorType::Rgba8,
                    ) {
                        tracing::error!(
                            "failed to write editor screenshot {}: {err}",
                            path.display()
                        );
                    }
                }
            }
            resources.buffer.unmap();
        }
        if let Ok(mut pool) = self.capture_pool.lock()
            && pool.len() < MAX_POOLED_CAPTURES
        {
            pool.push(resources);
        }
    }

    /// Presents a composed Editor GUI + live engine viewport frame through `overlay`, and
    /// optionally captures a lossless PNG of the composed Editor window to `capture_png`.
    /// Returns `true` when a swapchain texture was acquired and presented on this step.
    pub fn present_with_overlay(
        &mut self,
        window: &winit::window::Window,
        minimized: bool,
        overlay: &mut dyn crate::overlay::EditorOverlay,
        capture_png: Option<&std::path::Path>,
        main_thread_ms: f32,
        cursor_locked: bool,
    ) -> bool {
        let mut reconfigured = false;
        if !minimized && self.surface_dirty {
            self.surface.configure(&self.device, &self.config);
            self.surface_dirty = false;
            self.last_presented_frame = None;
            reconfigured = true;
        }
        self.capture_window();
        let frame = self.captures.latest.lock().unwrap().clone();
        let scene_frame = self.captures.latest_scene.lock().unwrap().clone();
        let game_frame = self.captures.latest_game.lock().unwrap().clone();
        let preview_tex = self.captures.latest_preview.lock().unwrap().clone();
        let thumbnail_texs = self.captures.latest_thumbnails.lock().unwrap().clone();
        let mut render_stats = frame.as_ref().map_or_default(|f| f.stats);
        render_stats.main_thread_ms = main_thread_ms;
        let mut game_render_stats = game_frame.as_ref().map_or(render_stats, |f| f.stats);
        game_render_stats.main_thread_ms = main_thread_ms;
        let device = self.device.clone();
        let queue = self.queue.clone();

        if let Some(path) = capture_png {
            let width = self.config.width.max(1);
            let height = self.config.height.max(1);
            let format = self.overlay_format();
            self.capture_overlay_png_with(
                window,
                width,
                height,
                format,
                path,
                frame.as_ref(),
                scene_frame.as_ref(),
                game_frame.as_ref(),
                preview_tex.as_ref(),
                &thumbnail_texs,
                render_stats,
                game_render_stats,
                cursor_locked,
                |ctx, blitter| overlay.render(ctx, blitter),
            );
        }

        let mut presented = false;
        if !minimized {
            let unpresented = if self.present_mode == PresentMode::AutoNoVsync {
                self.unpresented_drawables()
            } else {
                0
            };
            let since_last_present = self.last_present_attempt.map(|t| t.elapsed());
            if should_present_overlay(
                self.present_mode,
                self.needs_initial_present,
                reconfigured,
                unpresented,
                since_last_present,
            ) {
                let surface_texture = self.acquire_surface_texture();
                // Stamp completion time after acquire returns so a blocking `Timeout`
                // still gets the full `UNPRESENTED_WATCHDOG` backoff before retrying.
                self.last_present_attempt = Some(Instant::now());
                if let Some(surface_texture) = surface_texture {
                    let overlay_format = self.overlay_format;
                    let view = surface_texture
                        .texture
                        .create_view(&wgpu::TextureViewDescriptor {
                            format: Some(overlay_format),
                            ..Default::default()
                        });
                    let size = surface_texture.texture.size();
                    let ctx = crate::overlay::OverlayRenderContext {
                        window,
                        device: &device,
                        queue: &queue,
                        target_view: &view,
                        target_size: (size.width, size.height),
                        target_format: overlay_format,
                        has_engine_frame: frame.is_some(),
                        engine_frame_size: frame.as_ref().map_or((0, 0), |f| f.size),
                        engine_frame_id: frame.as_ref().map_or(0, |f| f.frame),
                        engine_frame_is_scene_view: frame.as_ref().is_some_and(|f| f.is_scene_view),
                        has_scene_frame: scene_frame.is_some(),
                        scene_frame_size: scene_frame.as_ref().map_or((0, 0), |f| f.size),
                        scene_frame_id: scene_frame.as_ref().map_or(0, |f| f.frame),
                        has_game_frame: game_frame.is_some(),
                        game_frame_size: game_frame.as_ref().map_or((0, 0), |f| f.size),
                        game_frame_id: game_frame.as_ref().map_or(0, |f| f.frame),
                        render_stats,
                        game_render_stats,
                        cursor_locked,
                    };
                    {
                        let mut blitter = PresenterViewportBlitter {
                            presenter: self,
                            frame: frame.as_ref(),
                            scene_frame: scene_frame.as_ref(),
                            game_frame: game_frame.as_ref(),
                            preview_tex: preview_tex.as_ref(),
                            thumbnail_texs: &thumbnail_texs,
                        };
                        overlay.render(&ctx, &mut blitter);
                    }
                    window.pre_present_notify();
                    self.queue.present(surface_texture);
                    self.last_present_attempt = Some(Instant::now());
                    self.last_presented_frame = frame.map(|f| f.frame);
                    self.needs_initial_present = false;
                    presented = true;
                }
            }
        }
        let _ = self.device.poll(wgpu::PollType::Poll);
        presented
    }

    /// Presents a secondary native OS Editor window sharing the same `wgpu::Device`, `Queue`, and
    /// live engine GPU textures (`Scene`, `Game`, asset previews, thumbnails).
    /// Returns `true` when a secondary swapchain texture was acquired and presented on this step.
    #[allow(clippy::too_many_arguments)]
    pub fn present_secondary_with_overlay(
        &mut self,
        id: crate::overlay::SecondaryWindowId,
        window: &winit::window::Window,
        surface: &mut SecondaryWindowSurface,
        minimized: bool,
        overlay: &mut dyn crate::overlay::EditorOverlay,
        capture_png: Option<&std::path::Path>,
        main_thread_ms: f32,
        cursor_locked: bool,
    ) -> bool {
        let mut reconfigured = false;
        if !minimized && surface.surface_dirty {
            surface.surface.configure(&self.device, &surface.config);
            surface.surface_dirty = false;
            reconfigured = true;
        }
        let frame = self.captures.latest.lock().unwrap().clone();
        let scene_frame = self.captures.latest_scene.lock().unwrap().clone();
        let game_frame = self.captures.latest_game.lock().unwrap().clone();
        let preview_tex = self.captures.latest_preview.lock().unwrap().clone();
        let thumbnail_texs = self.captures.latest_thumbnails.lock().unwrap().clone();
        let mut render_stats = frame.as_ref().map_or_default(|f| f.stats);
        render_stats.main_thread_ms = main_thread_ms;
        let mut game_render_stats = game_frame.as_ref().map_or(render_stats, |f| f.stats);
        game_render_stats.main_thread_ms = main_thread_ms;
        let device = self.device.clone();
        let queue = self.queue.clone();

        if let Some(path) = capture_png {
            let width = surface.config.width.max(1);
            let height = surface.config.height.max(1);
            let format = surface.overlay_format();
            self.capture_overlay_png_with(
                window,
                width,
                height,
                format,
                path,
                frame.as_ref(),
                scene_frame.as_ref(),
                game_frame.as_ref(),
                preview_tex.as_ref(),
                &thumbnail_texs,
                render_stats,
                game_render_stats,
                cursor_locked,
                |ctx, blitter| overlay.render_secondary(id, ctx, blitter),
            );
        }

        let mut presented = false;
        if !minimized {
            let unpresented = if surface.present_mode == PresentMode::AutoNoVsync {
                surface.unpresented_drawables()
            } else {
                0
            };
            let since_last_present = surface.last_present_attempt.map(|t| t.elapsed());
            if should_present_overlay(
                surface.present_mode,
                surface.needs_initial_present,
                reconfigured,
                unpresented,
                since_last_present,
            ) {
                let surface_texture = surface.acquire_surface_texture(&self.device);
                surface.last_present_attempt = Some(Instant::now());
                if let Some(surface_texture) = surface_texture {
                    let overlay_format = surface.overlay_format;
                    let view = surface_texture
                        .texture
                        .create_view(&wgpu::TextureViewDescriptor {
                            format: Some(overlay_format),
                            ..Default::default()
                        });
                    let size = surface_texture.texture.size();
                    let ctx = crate::overlay::OverlayRenderContext {
                        window,
                        device: &device,
                        queue: &queue,
                        target_view: &view,
                        target_size: (size.width, size.height),
                        target_format: overlay_format,
                        has_engine_frame: frame.is_some(),
                        engine_frame_size: frame.as_ref().map_or((0, 0), |f| f.size),
                        engine_frame_id: frame.as_ref().map_or(0, |f| f.frame),
                        engine_frame_is_scene_view: frame.as_ref().is_some_and(|f| f.is_scene_view),
                        has_scene_frame: scene_frame.is_some(),
                        scene_frame_size: scene_frame.as_ref().map_or((0, 0), |f| f.size),
                        scene_frame_id: scene_frame.as_ref().map_or(0, |f| f.frame),
                        has_game_frame: game_frame.is_some(),
                        game_frame_size: game_frame.as_ref().map_or((0, 0), |f| f.size),
                        game_frame_id: game_frame.as_ref().map_or(0, |f| f.frame),
                        render_stats,
                        game_render_stats,
                        cursor_locked,
                    };
                    {
                        let mut blitter = PresenterViewportBlitter {
                            presenter: self,
                            frame: frame.as_ref(),
                            scene_frame: scene_frame.as_ref(),
                            game_frame: game_frame.as_ref(),
                            preview_tex: preview_tex.as_ref(),
                            thumbnail_texs: &thumbnail_texs,
                        };
                        overlay.render_secondary(id, &ctx, &mut blitter);
                    }
                    window.pre_present_notify();
                    self.queue.present(surface_texture);
                    surface.last_present_attempt = Some(Instant::now());
                    surface.needs_initial_present = false;
                    presented = true;
                }
            }
        }
        let _ = self.device.poll(wgpu::PollType::Poll);
        presented
    }

    /// Processes pending window captures, presents the latest complete frame when the window is
    /// not minimized, and polls the GPU device so async readback callbacks fire.
    /// Returns `true` when a swapchain texture was acquired and presented on this step.
    pub fn present(&mut self, window: &winit::window::Window, minimized: bool) -> bool {
        let mut reconfigured = false;
        if !minimized && self.surface_dirty {
            self.surface.configure(&self.device, &self.config);
            self.surface_dirty = false;
            self.last_presented_frame = None;
            reconfigured = true;
        }
        self.capture_window();
        let mut presented = false;
        if !minimized {
            let frame = self.captures.latest.lock().unwrap().clone();
            let unpresented = if self.present_mode == PresentMode::AutoNoVsync {
                self.unpresented_drawables()
            } else {
                0
            };
            let since_last_present = self.last_present_attempt.map(|t| t.elapsed());
            if should_present_surface(
                self.present_mode,
                self.needs_initial_present,
                reconfigured,
                frame.as_ref().map(|f| f.frame),
                self.last_presented_frame,
                unpresented,
                since_last_present,
            ) {
                presented = self.present_surface(window, frame.as_ref());
            }
        }
        let _ = self.device.poll(wgpu::PollType::Poll);
        presented
    }

    /// Processes any queued captures and polls the GPU device without presenting a new frame.
    pub fn poll_captures(&mut self) {
        self.capture_window();
        let _ = self.device.poll(wgpu::PollType::Poll);
    }

    fn acquire_surface_texture(&mut self) -> Option<wgpu::SurfaceTexture> {
        match self.surface.get_current_texture() {
            wgpu::CurrentSurfaceTexture::Success(frame)
            | wgpu::CurrentSurfaceTexture::Suboptimal(frame) => Some(frame),
            wgpu::CurrentSurfaceTexture::Outdated | wgpu::CurrentSurfaceTexture::Lost => {
                self.surface.configure(&self.device, &self.config);
                self.last_presented_frame = None;
                match self.surface.get_current_texture() {
                    wgpu::CurrentSurfaceTexture::Success(frame)
                    | wgpu::CurrentSurfaceTexture::Suboptimal(frame) => Some(frame),
                    other => {
                        tracing::warn!(
                            "couldn't acquire swap chain texture after reconfiguring: {other:?}"
                        );
                        None
                    }
                }
            }
            wgpu::CurrentSurfaceTexture::Occluded => None,
            wgpu::CurrentSurfaceTexture::Timeout => {
                tracing::trace!("timed out acquiring swap chain texture");
                None
            }
            other => {
                tracing::error!("couldn't acquire swap chain texture: {other:?}");
                None
            }
        }
    }

    fn present_surface(
        &mut self,
        window: &winit::window::Window,
        frame: Option<&Presented>,
    ) -> bool {
        let surface_texture = self.acquire_surface_texture();
        // Stamp completion time after acquire returns so a blocking `SurfaceError::Timeout`
        // still gets the full `UNPRESENTED_WATCHDOG` backoff before retrying.
        self.last_present_attempt = Some(Instant::now());
        let Some(surface_texture) = surface_texture else {
            return false;
        };
        let view_format = self.view_format;
        let view = surface_texture
            .texture
            .create_view(&wgpu::TextureViewDescriptor {
                format: Some(view_format),
                ..Default::default()
            });
        let size = surface_texture.texture.size();
        let blit = frame.map(|frame| {
            let pipeline = self.pipelines.blit(&self.device, view_format);
            let srgb = view_format.is_srgb();
            let srgb_idx = usize::from(srgb);
            let params = self.params[srgb_idx]
                .get_or_insert_with(|| present_params(&self.device))
                .clone();
            let mode = present_mode(frame, srgb);
            let bits = mode.map(f32::to_bits);
            if self.params_bits[srgb_idx] != Some(bits) {
                self.queue
                    .write_buffer(&params, 0, bytemuck::cast_slice(&mode));
                self.params_bits[srgb_idx] = Some(bits);
            }
            let slot_idx = frame.slot % self.present_groups.len();
            let bind_group = match &self.present_groups[slot_idx] {
                Some((cached_view, cached_params, bg))
                    if *cached_view == frame.color && *cached_params == params =>
                {
                    bg.clone()
                }
                _ => {
                    let bg = present_bind_group(self, frame, &params);
                    self.present_groups[slot_idx] =
                        Some((frame.color.clone(), params.clone(), bg.clone()));
                    bg
                }
            };
            (pipeline, bind_group, frame.size, frame.fixed_game_view)
        });
        let mut encoder = self
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                label: Some("unbound present"),
            });
        {
            let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("unbound present"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: &view,
                    depth_slice: None,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                        store: wgpu::StoreOp::Store,
                    },
                })],
                depth_stencil_attachment: None,
                timestamp_writes: None,
                occlusion_query_set: None,
                multiview_mask: None,
            });
            if let Some((pipeline, bind_group, screen, fixed_game_view)) = &blit {
                draw_present(
                    &mut pass,
                    (pipeline, bind_group),
                    (size.width, size.height),
                    *screen,
                    *fixed_game_view,
                );
            }
        }
        self.queue.submit([encoder.finish()]);
        window.pre_present_notify();
        self.queue.present(surface_texture);
        self.last_presented_frame = frame.map(|f| f.frame);
        self.needs_initial_present = false;
        true
    }

    /// Draws the window captures asked for since the last render ([`WindowCaptures`]): each one's
    /// frame, as on the window, into a texture of the window's size and image format, read back
    /// off the main thread. One asked for before any frame was complete is the window's image
    /// then: black.
    fn capture_window(&mut self) {
        let mut pending = std::mem::take(&mut self.capture_scratch);
        pending.clear();
        {
            let mut guard = self.captures.pending.lock().unwrap();
            if !guard.is_empty() {
                std::mem::swap(&mut pending, &mut *guard);
            }
        }
        if !pending.is_empty() {
            let size = (self.config.width, self.config.height);
            let format = self.view_format;
            for capture in pending.drain(..) {
                let frame = capture.frame.clone();
                capture_frame(self, frame.as_ref(), size, format, capture);
            }
        }
        self.capture_scratch = pending;
    }
}

struct PresenterViewportBlitter<'a> {
    presenter: &'a mut Presenter,
    frame: Option<&'a Presented>,
    scene_frame: Option<&'a Presented>,
    game_frame: Option<&'a Presented>,
    preview_tex: Option<&'a PublishedPreviewTexture>,
    thumbnail_texs: &'a [PublishedPreviewTexture],
}

impl crate::overlay::ViewportBlitter for PresenterViewportBlitter<'_> {
    fn blit_latest_frame(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) -> bool {
        let Some(frame) = self.frame else {
            return false;
        };
        self.presenter
            .blit_presented_into(frame, encoder, target_view, target_size, target_format);
        true
    }

    fn blit_scene_frame(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) -> bool {
        let Some(frame) = self.scene_frame else {
            return false;
        };
        self.presenter
            .blit_presented_into(frame, encoder, target_view, target_size, target_format);
        true
    }

    fn blit_game_frame(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) -> bool {
        let Some(frame) = self.game_frame else {
            return false;
        };
        self.presenter
            .blit_presented_into(frame, encoder, target_view, target_size, target_format);
        true
    }

    fn blit_preview_texture(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
        expected_handle: u64,
        channel_mask: u8,
        mip_level: u32,
    ) -> Option<(u32, u32, u32)> {
        let preview = self.preview_tex?;
        if expected_handle != 0 && preview.handle != expected_handle {
            return None;
        }
        self.presenter.blit_preview_texture_into(
            preview,
            encoder,
            target_view,
            target_size,
            target_format,
            channel_mask,
            mip_level,
        )
    }

    fn blit_thumbnail_texture(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
        expected_handle: u64,
    ) -> Option<(u32, u32)> {
        if expected_handle == 0 {
            return None;
        }
        let thumb = self
            .thumbnail_texs
            .iter()
            .rev()
            .find(|t| t.handle == expected_handle)?;
        self.presenter.blit_thumbnail_texture_into(
            thumb,
            encoder,
            target_view,
            target_size,
            target_format,
        )
    }

    fn published_texture_generation(&self, expected_handle: u64) -> Option<u64> {
        if expected_handle == 0 {
            return None;
        }
        self.thumbnail_texs
            .iter()
            .rev()
            .find(|t| t.handle == expected_handle)
            .or_else(|| self.preview_tex.filter(|p| p.handle == expected_handle))
            .map(|t| t.generation)
    }

    fn blit_published_texture(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
        expected_handle: u64,
        channel_mask: u8,
        mip_level: u32,
    ) -> Option<(u32, u32, u32)> {
        if expected_handle == 0 {
            return None;
        }
        let tex = self
            .thumbnail_texs
            .iter()
            .rev()
            .find(|t| t.handle == expected_handle)
            .or_else(|| self.preview_tex.filter(|p| p.handle == expected_handle))?;
        blit_published_texture_stateless(
            &self.presenter.device,
            &self.presenter.queue,
            &mut self.presenter.pipelines,
            &self.presenter.sampler,
            &mut self.presenter.published_params,
            tex,
            encoder,
            target_view,
            target_size,
            target_format,
            channel_mask,
            mip_level,
        )
    }
}

/// Computes the uniform `mode` vector consumed by `crates/unbound-render/shaders/blit.wgsl`
/// for published Editor preview, thumbnail, and custom-GUI texture blits.
///
/// `channel_mask`: `0` = RGBA over checker, `1` = RGB, `2` = R, `3` = G, `4` = B, `5` = A,
/// `6` = premultiplied RGBA for `egui` compositing. When `alpha_only_r8` is true (`Alpha8`
/// stored in 1-byte `R8Unorm` GPU memory), `16.0` is added to `mode.w` so `fs_blit` reads the
/// alpha channel from `.r` instead of sampling red-on-black `(a, 0, 0, 1)`.
fn published_blit_shader_mode(
    gamma_source: bool,
    srgb_target: bool,
    top_down: bool,
    alpha_only_r8: bool,
    channel_mask: u8,
) -> [f32; 4] {
    let ch = channel_mask.min(6);
    let mode_w = f32::from(ch + 1 + if alpha_only_r8 { 16 } else { 0 });
    [
        if gamma_source { 1.0 } else { 0.0 },
        if srgb_target { 1.0 } else { 0.0 },
        if top_down { 1.0 } else { 0.0 },
        mode_w,
    ]
}

/// Blits a published texture into `target_view` using a cached per-mode uniform buffer so multiple
/// textures with different channel masks can safely share one `CommandEncoder` without overwriting
/// each other's uniform state prior to submission and without per-call GPU buffer allocation.
#[allow(clippy::too_many_arguments)]
fn blit_published_texture_stateless(
    device: &wgpu::Device,
    queue: &wgpu::Queue,
    pipelines: &mut Pipelines,
    sampler: &wgpu::Sampler,
    params_cache: &mut [Option<wgpu::Buffer>; 112],
    tex: &PublishedPreviewTexture,
    encoder: &mut wgpu::CommandEncoder,
    target_view: &wgpu::TextureView,
    target_size: (u32, u32),
    target_format: wgpu::TextureFormat,
    channel_mask: u8,
    mip_level: u32,
) -> Option<(u32, u32, u32)> {
    let fmt = tex.texture.format();
    if !matches!(
        fmt.sample_type(None, Some(device.features())),
        Some(wgpu::TextureSampleType::Float { filterable: true })
    ) {
        return None;
    }
    let mip = mip_level.min(tex.mip_count.saturating_sub(1));
    let pipeline = pipelines.blit(device, target_format);
    let ch = channel_mask.min(6);
    let alpha_only_r8 = tex.alpha_only && fmt == wgpu::TextureFormat::R8Unorm;
    let flags_idx = usize::from(tex.gamma_source)
        | (usize::from(target_format.is_srgb()) << 1)
        | (usize::from(tex.top_down) << 2)
        | (usize::from(alpha_only_r8) << 3);
    let cache_idx = flags_idx * 7 + usize::from(ch);
    let params = params_cache[cache_idx]
        .get_or_insert_with(|| {
            let buf = present_params(device);
            let mode = published_blit_shader_mode(
                tex.gamma_source,
                target_format.is_srgb(),
                tex.top_down,
                alpha_only_r8,
                ch,
            );
            queue.write_buffer(&buf, 0, bytemuck::cast_slice(&mode));
            buf
        })
        .clone();
    let view = tex.texture.create_view(&wgpu::TextureViewDescriptor {
        label: Some("unbound editor published texture view"),
        dimension: Some(wgpu::TextureViewDimension::D2),
        base_mip_level: mip,
        mip_level_count: Some(1),
        base_array_layer: 0,
        array_layer_count: Some(1),
        ..Default::default()
    });
    let bind_group = device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: Some("unbound editor published texture blit"),
        layout: &pipelines.blit_layout,
        entries: &[
            wgpu::BindGroupEntry {
                binding: 0,
                resource: wgpu::BindingResource::TextureView(&view),
            },
            wgpu::BindGroupEntry {
                binding: 1,
                resource: wgpu::BindingResource::Sampler(sampler),
            },
            wgpu::BindGroupEntry {
                binding: 2,
                resource: params.as_entire_binding(),
            },
        ],
    });
    let clear = if channel_mask == 6 {
        wgpu::Color::TRANSPARENT
    } else {
        wgpu::Color {
            r: 0.14,
            g: 0.14,
            b: 0.15,
            a: 1.0,
        }
    };
    let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
        label: Some("unbound editor published texture blit"),
        color_attachments: &[Some(wgpu::RenderPassColorAttachment {
            view: target_view,
            depth_slice: None,
            resolve_target: None,
            ops: wgpu::Operations {
                load: wgpu::LoadOp::Clear(clear),
                store: wgpu::StoreOp::Store,
            },
        })],
        depth_stencil_attachment: None,
        timestamp_writes: None,
        occlusion_query_set: None,
        multiview_mask: None,
    });
    let present_src = if tex.is_render_target {
        (tex.width.max(1), tex.height.max(1))
    } else {
        target_size
    };
    draw_present(
        &mut pass,
        (&pipeline, &bind_group),
        target_size,
        present_src,
        false,
    );
    Some((tex.width, tex.height, tex.mip_count))
}

// OpenGL can support texture views without supporting alternate surface views.
// The presenter and egui both choose their transfer function from the actual target.
fn surface_views(
    format: wgpu::TextureFormat,
    flags: wgpu::DownlevelFlags,
) -> (wgpu::TextureFormat, wgpu::TextureFormat) {
    if flags.contains(wgpu::DownlevelFlags::SURFACE_VIEW_FORMATS) {
        (format.add_srgb_suffix(), format.remove_srgb_suffix())
    } else {
        (format, format)
    }
}

fn select_surface_format(formats: &[wgpu::TextureFormat]) -> anyhow::Result<wgpu::TextureFormat> {
    let first = *formats
        .first()
        .context("window surface reports no supported texture formats")?;
    for &format in formats {
        if format == wgpu::TextureFormat::Rgba8UnormSrgb
            || format == wgpu::TextureFormat::Bgra8UnormSrgb
        {
            return Ok(format);
        }
    }
    Ok(first)
}

fn present_mode_uses_hardware_vsync(mode: wgpu::PresentMode) -> bool {
    matches!(
        mode,
        wgpu::PresentMode::Fifo | wgpu::PresentMode::FifoRelaxed
    )
}

fn resolve_present_mode(
    requested: PresentMode,
    supported: &[wgpu::PresentMode],
) -> wgpu::PresentMode {
    let fallbacks: &[wgpu::PresentMode] = match requested {
        PresentMode::AutoVsync => &[wgpu::PresentMode::FifoRelaxed, wgpu::PresentMode::Fifo],
        PresentMode::AutoNoVsync => &[
            wgpu::PresentMode::Immediate,
            wgpu::PresentMode::Mailbox,
            wgpu::PresentMode::Fifo,
        ],
    };
    fallbacks
        .iter()
        .copied()
        .find(|mode| supported.contains(mode))
        .or_else(|| supported.first().copied())
        .unwrap_or(wgpu::PresentMode::Fifo)
}

/// Shared non-blocking drawable-pool pacing guard for [`PresentMode::AutoNoVsync`].
///
/// While a previously presented drawable is still awaiting compositor presentation
/// (`unpresented_drawables > 0`) within [`UNPRESENTED_WATCHDOG`], skipping swapchain acquisition
/// keeps at least one drawable free in `CAMetalLayer`'s pool so `nextDrawable` never stalls the
/// main thread when WindowServer or ProMotion recycles drawables at 60–120 Hz.
fn metal_drawable_busy(
    present_mode: PresentMode,
    unpresented_drawables: u32,
    since_last_present: Option<Duration>,
) -> bool {
    present_mode == PresentMode::AutoNoVsync
        && unpresented_drawables > 0
        && since_last_present.is_some_and(|elapsed| elapsed < UNPRESENTED_WATCHDOG)
}

/// Decides whether `Presenter::present_with_overlay` should acquire a swapchain texture and submit
/// an Editor UI + viewport present on this loop iteration.
///
/// Unlike [`should_present_surface`], Editor overlay presentation must still run when no new engine
/// frame was produced (e.g. Edit Mode UI hover/typing or paused Play Mode) whenever a swapchain
/// drawable is ready, while sharing [`metal_drawable_busy`] so uncapped Play Mode never stalls the
/// main thread inside `CAMetalLayer nextDrawable`.
fn should_present_overlay(
    present_mode: PresentMode,
    needs_initial_present: bool,
    reconfigured: bool,
    unpresented_drawables: u32,
    since_last_present: Option<Duration>,
) -> bool {
    if needs_initial_present || reconfigured {
        return true;
    }
    !metal_drawable_busy(present_mode, unpresented_drawables, since_last_present)
}

/// Decides whether `Presenter::present` should acquire a swapchain texture and submit a present
/// on this loop iteration.
///
/// - Startup (`needs_initial_present`) and surface reconfiguration (`reconfigured`) always present
///   so the window maps and reflects resizes/mode switches immediately.
/// - [`PresentMode::AutoVsync`] always presents every frame when a frame is available so vertical
///   sync continues pacing the frame loop.
/// - [`PresentMode::AutoNoVsync`] skips presenting when no newer frame has been produced since the
///   last present, or while [`metal_drawable_busy`] reports an in-flight drawable awaiting
///   compositor presentation.
fn should_present_surface(
    present_mode: PresentMode,
    needs_initial_present: bool,
    reconfigured: bool,
    frame_id: Option<u64>,
    last_presented_frame: Option<u64>,
    unpresented_drawables: u32,
    since_last_present: Option<Duration>,
) -> bool {
    if needs_initial_present || reconfigured {
        return true;
    }
    let Some(frame_id) = frame_id else {
        return false;
    };
    if present_mode == PresentMode::AutoVsync {
        return true;
    }
    if last_presented_frame == Some(frame_id) {
        return false;
    }
    !metal_drawable_busy(present_mode, unpresented_drawables, since_last_present)
}

/// The present blit's parameters buffer.
fn present_params(device: &wgpu::Device) -> wgpu::Buffer {
    device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("unbound present params"),
        size: 16,
        usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    })
}

/// The present blit's parameters for a frame on an sRGB output or not: gamma frames hold gamma
/// values, which the blit linearizes for an sRGB output.
fn present_mode(frame: &Presented, srgb: bool) -> [f32; 4] {
    [
        if frame.color_space == 0 { 1.0 } else { 0.0 },
        if srgb { 1.0 } else { 0.0 },
        if frame.top_down { 1.0 } else { 0.0 },
        0.0,
    ]
}

/// Creates a present blit bind group for a frame and parameters buffer.
fn create_present_bind_group(
    device: &wgpu::Device,
    layout: &wgpu::BindGroupLayout,
    sampler: &wgpu::Sampler,
    frame: &Presented,
    params: &wgpu::Buffer,
) -> wgpu::BindGroup {
    device.create_bind_group(&wgpu::BindGroupDescriptor {
        label: Some("unbound present"),
        layout,
        entries: &[
            wgpu::BindGroupEntry {
                binding: 0,
                resource: wgpu::BindingResource::TextureView(&frame.color),
            },
            wgpu::BindGroupEntry {
                binding: 1,
                resource: wgpu::BindingResource::Sampler(sampler),
            },
            wgpu::BindGroupEntry {
                binding: 2,
                resource: params.as_entire_binding(),
            },
        ],
    })
}

/// The present blit's bind group for a frame and parameters buffer.
fn present_bind_group(
    presenter: &Presenter,
    frame: &Presented,
    params: &wgpu::Buffer,
) -> wgpu::BindGroup {
    create_present_bind_group(
        &presenter.device,
        &presenter.pipelines.blit_layout,
        &presenter.sampler,
        frame,
        params,
    )
}

/// Draws the presented frame into a pass on an output of `output` pixels: the whole output, or
/// the fixed Game view's rectangle of it.
fn draw_present(
    pass: &mut wgpu::RenderPass,
    (pipeline, bind_group): (&wgpu::RenderPipeline, &wgpu::BindGroup),
    output: (u32, u32),
    screen: (u32, u32),
    fixed_game_view: bool,
) {
    let rect = presentation_rect(output, screen, fixed_game_view);
    let width = output.0 as f32;
    let height = output.1 as f32;
    let x = rect[0].round_ties_even().clamp(0.0, width);
    let y = rect[1].round_ties_even().clamp(0.0, height);
    let w = rect[2].min(width - x);
    let h = rect[3].min(height - y);
    if w <= 0.0 || h <= 0.0 {
        return;
    }
    pass.set_viewport(x, y, w, h, 0.0, 1.0);
    pass.set_pipeline(pipeline);
    pass.set_bind_group(0, bind_group, &[]);
    pass.draw(0..3, 0..1);
}

/// Draws one capture of `frame` as the window shows it on an output of `size` and `format`
/// (black without a frame), reusing pooled GPU resources and a dedicated capture worker thread.
fn capture_frame(
    presenter: &mut Presenter,
    frame: Option<&Presented>,
    size: (u32, u32),
    format: wgpu::TextureFormat,
    capture: WindowCapture,
) {
    let (width, height) = (size.0.max(1), size.1.max(1));
    let resources = presenter.acquire_capture_resources(width, height, format);
    let extent = wgpu::Extent3d {
        width,
        height,
        depth_or_array_layers: 1,
    };
    let blit = frame.map(|frame| {
        presenter.queue.write_buffer(
            &resources.params,
            0,
            bytemuck::cast_slice(&present_mode(frame, format.is_srgb())),
        );
        let pipeline = presenter.pipelines.blit(&presenter.device, format);
        (
            pipeline,
            present_bind_group(presenter, frame, &resources.params),
            frame,
        )
    });
    let mut encoder = presenter
        .device
        .create_command_encoder(&wgpu::CommandEncoderDescriptor {
            label: Some("unbound window capture"),
        });
    {
        let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("unbound window capture"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &resources.texture_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        if let Some((pipeline, bind_group, frame)) = &blit {
            draw_present(
                &mut pass,
                (pipeline, bind_group),
                (width, height),
                frame.size,
                frame.fixed_game_view,
            );
        }
    }
    encoder.copy_texture_to_buffer(
        resources.texture.as_image_copy(),
        wgpu::TexelCopyBufferInfo {
            buffer: &resources.buffer,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(resources.row_bytes),
                rows_per_image: Some(height),
            },
        },
        extent,
    );
    presenter.queue.submit([encoder.finish()]);
    let buffer = resources.buffer.clone();
    let worker = presenter.capture_worker();
    let pool = presenter.capture_pool.clone();
    buffer
        .slice(..)
        .map_async(wgpu::MapMode::Read, move |result| {
            // Encoding a PNG or pushing a remote frame runs on the dedicated capture worker thread
            // rather than the thread polling the GPU device.
            if let Err(send_err) = worker.send(CaptureJob {
                result,
                resources,
                target: capture.target,
                pool,
            }) {
                complete_capture(
                    send_err.0.target,
                    0,
                    0,
                    Err(anyhow::anyhow!("capture worker exited")),
                );
            }
        });
}

fn process_capture_job(job: CaptureJob) {
    let CaptureJob {
        result,
        resources,
        target,
        pool,
    } = job;
    let (width, height, row_bytes, format) = (
        resources.width,
        resources.height,
        resources.row_bytes,
        resources.format,
    );
    let image = match result {
        Ok(()) => {
            let decoded = {
                let slice = resources.buffer.slice(..);
                match slice.get_mapped_range() {
                    Ok(data) => rgba_rows(&data, width, height, row_bytes, format),
                    Err(e) => Err(anyhow::anyhow!("{e}")),
                }
            };
            resources.buffer.unmap();
            if let Ok(mut pool) = pool.lock()
                && pool.len() < MAX_POOLED_CAPTURES
            {
                pool.push(resources);
            }
            decoded
        }
        Err(e) => Err(anyhow::Error::from(e)),
    };
    complete_capture(target, width, height, image);
}

fn complete_capture(
    target: CaptureTarget,
    width: u32,
    height: u32,
    image: anyhow::Result<image::RgbaImage>,
) {
    match target {
        CaptureTarget::Png { path, written } => {
            match image.and_then(|img| write_png(&img, &path)) {
                Ok(()) => tracing::info!("screenshot written to {}", path.display()),
                Err(e) => tracing::error!("writing the screenshot {}: {e:#}", path.display()),
            }
            written();
        }
        CaptureTarget::Rgba { done } => match image {
            Ok(img) => done(Some((width, height, img.into_raw()))),
            Err(e) => {
                tracing::warn!("remote: the window's image cannot be streamed: {e:#}");
                done(None);
            }
        },
    }
}

/// A window image read back (rows `row_bytes` apart, RGBA or BGRA, 8 bits) as an RGBA image.
fn rgba_rows(
    data: &[u8],
    width: u32,
    height: u32,
    row_bytes: u32,
    format: wgpu::TextureFormat,
) -> anyhow::Result<image::RgbaImage> {
    use wgpu::TextureFormat as F;
    let bgra = match format {
        F::Bgra8Unorm | F::Bgra8UnormSrgb => true,
        F::Rgba8Unorm | F::Rgba8UnormSrgb => false,
        other => anyhow::bail!("unsupported window image format {other:?}"),
    };
    let mut rgba = Vec::with_capacity((width * height * 4) as usize);
    for row in data.chunks(row_bytes as usize).take(height as usize) {
        for px in row[..(width * 4) as usize].as_chunks::<4>().0 {
            let [r, g, b] = if bgra {
                [px[2], px[1], px[0]]
            } else {
                [px[0], px[1], px[2]]
            };
            rgba.extend_from_slice(&[r, g, b, 255]);
        }
    }
    image::RgbaImage::from_raw(width, height, rgba)
        .ok_or_else(|| anyhow::anyhow!("the window image's size does not match its data"))
}

fn write_png(image: &image::RgbaImage, path: &std::path::Path) -> anyhow::Result<()> {
    if let Some(parent) = path.parent()
        && !parent.as_os_str().is_empty()
    {
        std::fs::create_dir_all(parent)?;
    }
    image.save_with_format(path, image::ImageFormat::Png)?;
    Ok(())
}

/// Captures the latest presented offscreen frame from `captures` as a lossless PNG at `path`.
pub(crate) fn capture_latest_png(
    resources: &device::RenderResources,
    captures: &WindowCaptures,
    size: (u32, u32),
    path: &std::path::Path,
) -> anyhow::Result<()> {
    captures.backend.flush();
    let frame = captures.latest.lock().unwrap().clone().ok_or_else(|| {
        anyhow::anyhow!(
            "no rendered frame available for headless screenshot (step at least 1 frame)"
        )
    })?;
    let (width, height) = (size.0.max(1), size.1.max(1));
    let format = wgpu::TextureFormat::Rgba8UnormSrgb;
    let extent = wgpu::Extent3d {
        width,
        height,
        depth_or_array_layers: 1,
    };
    let texture = resources.device.create_texture(&wgpu::TextureDescriptor {
        label: Some("unbound headless capture"),
        size: extent,
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let texture_view = texture.create_view(&wgpu::TextureViewDescriptor::default());
    let row_bytes = (width * 4).next_multiple_of(wgpu::COPY_BYTES_PER_ROW_ALIGNMENT);
    let buffer = resources.device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("unbound headless capture"),
        size: u64::from(row_bytes) * u64::from(height),
        usage: wgpu::BufferUsages::MAP_READ | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let params = present_params(&resources.device);
    resources.queue.write_buffer(
        &params,
        0,
        bytemuck::cast_slice(&present_mode(&frame, format.is_srgb())),
    );
    let sampler = resources.device.create_sampler(&wgpu::SamplerDescriptor {
        label: Some("unbound headless capture"),
        mag_filter: wgpu::FilterMode::Linear,
        min_filter: wgpu::FilterMode::Linear,
        ..Default::default()
    });
    let mut pipelines = Pipelines::new(&resources.device, resources.pipeline_cache.clone());
    let bind_group = create_present_bind_group(
        &resources.device,
        &pipelines.blit_layout,
        &sampler,
        &frame,
        &params,
    );
    let pipeline = pipelines.blit(&resources.device, format);
    let mut encoder = resources
        .device
        .create_command_encoder(&wgpu::CommandEncoderDescriptor {
            label: Some("unbound headless capture"),
        });
    {
        let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("unbound headless capture"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: &texture_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        draw_present(
            &mut pass,
            (&pipeline, &bind_group),
            (width, height),
            frame.size,
            frame.fixed_game_view,
        );
    }
    encoder.copy_texture_to_buffer(
        texture.as_image_copy(),
        wgpu::TexelCopyBufferInfo {
            buffer: &buffer,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(row_bytes),
                rows_per_image: Some(height),
            },
        },
        extent,
    );
    resources.queue.submit([encoder.finish()]);
    let (tx, rx) = std::sync::mpsc::sync_channel(1);
    buffer.slice(..).map_async(wgpu::MapMode::Read, move |res| {
        let _ = tx.send(res);
    });
    resources
        .device
        .poll(wgpu::PollType::wait_indefinitely())
        .map_err(|e| anyhow::anyhow!("polling GPU device for headless screenshot failed: {e}"))?;
    rx.recv()
        .context("headless screenshot readback channel closed")?
        .map_err(|e| anyhow::anyhow!("mapping headless screenshot buffer failed: {e}"))?;
    let image = {
        let slice = buffer.slice(..);
        let mapped = slice.get_mapped_range().map_err(|e| {
            anyhow::anyhow!("reading mapped headless screenshot buffer failed: {e}")
        })?;
        rgba_rows(&mapped, width, height, row_bytes, format)
    };
    buffer.unmap();
    let image = image?;
    write_png(&image, path)?;
    tracing::info!("headless screenshot written to {}", path.display());
    Ok(())
}

struct HeadlessOverlayBlitter<'a> {
    device: &'a wgpu::Device,
    queue: &'a wgpu::Queue,
    pipelines: &'a mut Pipelines,
    sampler: &'a wgpu::Sampler,
    published_params: [Option<wgpu::Buffer>; 112],
    frame: Option<&'a Presented>,
    scene_frame: Option<&'a Presented>,
    game_frame: Option<&'a Presented>,
    preview_tex: Option<&'a PublishedPreviewTexture>,
    thumbnail_texs: &'a [PublishedPreviewTexture],
}

impl HeadlessOverlayBlitter<'_> {
    fn blit_presented(
        &mut self,
        presented: &Presented,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) {
        let params = present_params(self.device);
        self.queue.write_buffer(
            &params,
            0,
            bytemuck::cast_slice(&present_mode(presented, target_format.is_srgb())),
        );
        let bind_group = create_present_bind_group(
            self.device,
            &self.pipelines.blit_layout,
            self.sampler,
            presented,
            &params,
        );
        let pipeline = self.pipelines.blit(self.device, target_format);
        let mut pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
            label: Some("unbound headless overlay viewport blit"),
            color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                view: target_view,
                depth_slice: None,
                resolve_target: None,
                ops: wgpu::Operations {
                    load: wgpu::LoadOp::Clear(wgpu::Color::BLACK),
                    store: wgpu::StoreOp::Store,
                },
            })],
            depth_stencil_attachment: None,
            timestamp_writes: None,
            occlusion_query_set: None,
            multiview_mask: None,
        });
        draw_present(
            &mut pass,
            (&pipeline, &bind_group),
            target_size,
            presented.size,
            false,
        );
    }
}

impl crate::overlay::ViewportBlitter for HeadlessOverlayBlitter<'_> {
    fn blit_latest_frame(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) -> bool {
        let Some(frame) = self.frame else {
            return false;
        };
        self.blit_presented(frame, encoder, target_view, target_size, target_format);
        true
    }

    fn blit_scene_frame(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) -> bool {
        let Some(frame) = self.scene_frame else {
            return false;
        };
        self.blit_presented(frame, encoder, target_view, target_size, target_format);
        true
    }

    fn blit_game_frame(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
    ) -> bool {
        let Some(frame) = self.game_frame else {
            return false;
        };
        self.blit_presented(frame, encoder, target_view, target_size, target_format);
        true
    }

    fn blit_preview_texture(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
        expected_handle: u64,
        channel_mask: u8,
        mip_level: u32,
    ) -> Option<(u32, u32, u32)> {
        let preview = self.preview_tex?;
        if expected_handle != 0 && preview.handle != expected_handle {
            return None;
        }
        blit_published_texture_stateless(
            self.device,
            self.queue,
            self.pipelines,
            self.sampler,
            &mut self.published_params,
            preview,
            encoder,
            target_view,
            target_size,
            target_format,
            channel_mask,
            mip_level,
        )
    }

    fn blit_thumbnail_texture(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
        expected_handle: u64,
    ) -> Option<(u32, u32)> {
        if expected_handle == 0 {
            return None;
        }
        let thumb = self
            .thumbnail_texs
            .iter()
            .rev()
            .find(|t| t.handle == expected_handle)?;
        blit_published_texture_stateless(
            self.device,
            self.queue,
            self.pipelines,
            self.sampler,
            &mut self.published_params,
            thumb,
            encoder,
            target_view,
            target_size,
            target_format,
            0,
            0,
        )
        .map(|(w, h, _)| (w, h))
    }

    fn published_texture_generation(&self, expected_handle: u64) -> Option<u64> {
        if expected_handle == 0 {
            return None;
        }
        self.thumbnail_texs
            .iter()
            .rev()
            .find(|t| t.handle == expected_handle)
            .or_else(|| self.preview_tex.filter(|p| p.handle == expected_handle))
            .map(|t| t.generation)
    }

    fn blit_published_texture(
        &mut self,
        encoder: &mut wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        target_format: wgpu::TextureFormat,
        expected_handle: u64,
        channel_mask: u8,
        mip_level: u32,
    ) -> Option<(u32, u32, u32)> {
        if expected_handle == 0 {
            return None;
        }
        let tex = self
            .thumbnail_texs
            .iter()
            .rev()
            .find(|t| t.handle == expected_handle)
            .or_else(|| self.preview_tex.filter(|p| p.handle == expected_handle))?;
        blit_published_texture_stateless(
            self.device,
            self.queue,
            self.pipelines,
            self.sampler,
            &mut self.published_params,
            tex,
            encoder,
            target_view,
            target_size,
            target_format,
            channel_mask,
            mip_level,
        )
    }
}

/// Renders one headless offscreen frame of `overlay` (optionally saving it to `capture_path`).
pub(crate) fn render_headless_overlay(
    resources: &device::RenderResources,
    captures: &WindowCaptures,
    overlay: &mut dyn crate::overlay::EditorOverlay,
    size: (u32, u32),
    capture_path: Option<&std::path::Path>,
) -> anyhow::Result<()> {
    captures.backend.flush();
    let frame = captures.latest.lock().unwrap().clone();
    let scene_frame = captures.latest_scene.lock().unwrap().clone();
    let game_frame = captures.latest_game.lock().unwrap().clone();
    let preview_tex = captures.latest_preview.lock().unwrap().clone();
    let thumbnail_texs = captures.latest_thumbnails.lock().unwrap().clone();
    let (width, height) = (size.0.max(1), size.1.max(1));
    let format = wgpu::TextureFormat::Rgba8Unorm;
    let extent = wgpu::Extent3d {
        width,
        height,
        depth_or_array_layers: 1,
    };
    let texture = resources.device.create_texture(&wgpu::TextureDescriptor {
        label: Some("unbound headless overlay target"),
        size: extent,
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let texture_view = texture.create_view(&wgpu::TextureViewDescriptor::default());
    let sampler = resources.device.create_sampler(&wgpu::SamplerDescriptor {
        label: Some("unbound headless overlay sampler"),
        mag_filter: wgpu::FilterMode::Linear,
        min_filter: wgpu::FilterMode::Linear,
        ..Default::default()
    });
    let mut pipelines = Pipelines::new(&resources.device, resources.pipeline_cache.clone());
    let ctx = crate::overlay::HeadlessOverlayRenderContext {
        device: &resources.device,
        queue: &resources.queue,
        target_view: &texture_view,
        target_size: (width, height),
        target_format: format,
        has_engine_frame: frame.is_some(),
        engine_frame_size: frame.as_ref().map_or((0, 0), |f| f.size),
        has_scene_frame: scene_frame.is_some(),
        scene_frame_size: scene_frame.as_ref().map_or((0, 0), |f| f.size),
        has_game_frame: game_frame.is_some(),
        game_frame_size: game_frame.as_ref().map_or((0, 0), |f| f.size),
    };
    let mut blitter = HeadlessOverlayBlitter {
        device: &resources.device,
        queue: &resources.queue,
        pipelines: &mut pipelines,
        sampler: &sampler,
        published_params: std::array::from_fn(|_| None),
        frame: frame.as_ref(),
        scene_frame: scene_frame.as_ref(),
        game_frame: game_frame.as_ref(),
        preview_tex: preview_tex.as_ref(),
        thumbnail_texs: &thumbnail_texs,
    };
    overlay.render_headless_frame(&ctx, &mut blitter);

    let Some(path) = capture_path else {
        return Ok(());
    };
    let row_bytes = (width * 4).next_multiple_of(wgpu::COPY_BYTES_PER_ROW_ALIGNMENT);
    let buffer = resources.device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("unbound headless overlay capture"),
        size: u64::from(row_bytes) * u64::from(height),
        usage: wgpu::BufferUsages::MAP_READ | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    });
    let mut encoder = resources
        .device
        .create_command_encoder(&wgpu::CommandEncoderDescriptor {
            label: Some("unbound headless overlay copy"),
        });
    encoder.copy_texture_to_buffer(
        texture.as_image_copy(),
        wgpu::TexelCopyBufferInfo {
            buffer: &buffer,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(row_bytes),
                rows_per_image: Some(height),
            },
        },
        extent,
    );
    resources.queue.submit([encoder.finish()]);
    let (tx, rx) = std::sync::mpsc::sync_channel(1);
    buffer.slice(..).map_async(wgpu::MapMode::Read, move |res| {
        let _ = tx.send(res);
    });
    resources
        .device
        .poll(wgpu::PollType::wait_indefinitely())
        .map_err(|e| {
            anyhow::anyhow!("polling GPU device for headless overlay screenshot failed: {e}")
        })?;
    rx.recv()
        .context("headless overlay screenshot readback channel closed")?
        .map_err(|e| anyhow::anyhow!("mapping headless overlay screenshot buffer failed: {e}"))?;
    let image = {
        let slice = buffer.slice(..);
        let mapped = slice.get_mapped_range().map_err(|e| {
            anyhow::anyhow!("reading mapped headless overlay screenshot buffer failed: {e}")
        })?;
        rgba_rows(&mapped, width, height, row_bytes, format)
    };
    buffer.unmap();
    let image = image?;
    write_png(&image, path)?;
    tracing::info!(
        "headless editor overlay screenshot written to {}",
        path.display()
    );
    Ok(())
}

/// Presentation follows host resizes even when rendering retains an older screen frame.
/// The fixed-view rule matches Screen.PresentationRect, in physical pixels on both sides.
fn presentation_rect(output: (u32, u32), screen: (u32, u32), fixed: bool) -> [f32; 4] {
    let (width, height) = (output.0 as f32, output.1 as f32);
    if !fixed {
        return [0.0, 0.0, width, height];
    }
    let (sw, sh) = (screen.0.max(1) as f32, screen.1.max(1) as f32);
    let scale = (width / sw).min(height / sh);
    let scale = if scale > 1.0 { scale.floor() } else { scale };
    let (w, h) = (sw * scale, sh * scale);
    [(width - w) * 0.5, (height - h) * 0.5, w, h]
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn presentation_respects_surface_view_support() {
        use wgpu::{DownlevelFlags as F, TextureFormat::*};
        for fmt in [Rgba8UnormSrgb, Rgba8Unorm] {
            assert_eq!(surface_views(fmt, F::VIEW_FORMATS), (fmt, fmt));
            assert_eq!(
                surface_views(fmt, F::SURFACE_VIEW_FORMATS),
                (Rgba8UnormSrgb, Rgba8Unorm)
            );
        }
    }

    /// A read-back window image is its rows without their padding, BGRA or RGBA as RGBA, opaque;
    /// another format is refused.
    #[test]
    fn window_images_read_back_as_opaque_rgba_rows() {
        // Two rows of two pixels, each row padded to eight bytes beyond its pixels.
        let rows: Vec<u8> = [
            [1, 2, 3, 4, 5, 6, 7, 8],
            [9, 9, 9, 9, 9, 9, 9, 9],
            [11, 12, 13, 14, 15, 16, 17, 18],
            [9, 9, 9, 9, 9, 9, 9, 9],
        ]
        .concat();
        let bgra = rgba_rows(&rows, 2, 2, 16, wgpu::TextureFormat::Bgra8UnormSrgb).unwrap();
        assert_eq!(
            bgra.into_raw(),
            [3, 2, 1, 255, 7, 6, 5, 255, 13, 12, 11, 255, 17, 16, 15, 255]
        );
        let rgba = rgba_rows(&rows, 2, 2, 16, wgpu::TextureFormat::Rgba8Unorm).unwrap();
        assert_eq!(
            rgba.into_raw(),
            [1, 2, 3, 255, 5, 6, 7, 255, 11, 12, 13, 255, 15, 16, 17, 255]
        );
        assert!(rgba_rows(&rows, 2, 2, 16, wgpu::TextureFormat::Rgba16Float).is_err());
    }

    #[test]
    fn resolve_present_mode_matches_vsync_and_no_vsync_fallbacks() {
        let metal_modes = [wgpu::PresentMode::Fifo, wgpu::PresentMode::Immediate];
        assert_eq!(
            resolve_present_mode(PresentMode::AutoVsync, &metal_modes),
            wgpu::PresentMode::Fifo
        );
        assert_eq!(
            resolve_present_mode(PresentMode::AutoNoVsync, &metal_modes),
            wgpu::PresentMode::Immediate
        );

        let vulkan_modes = [
            wgpu::PresentMode::Fifo,
            wgpu::PresentMode::FifoRelaxed,
            wgpu::PresentMode::Mailbox,
        ];
        assert_eq!(
            resolve_present_mode(PresentMode::AutoVsync, &vulkan_modes),
            wgpu::PresentMode::FifoRelaxed
        );
        assert_eq!(
            resolve_present_mode(PresentMode::AutoNoVsync, &vulkan_modes),
            wgpu::PresentMode::Mailbox
        );

        let fifo_only = [wgpu::PresentMode::Fifo];
        assert_eq!(
            resolve_present_mode(PresentMode::AutoNoVsync, &fifo_only),
            wgpu::PresentMode::Fifo
        );
        assert_eq!(
            resolve_present_mode(PresentMode::AutoNoVsync, &[]),
            wgpu::PresentMode::Fifo
        );
    }

    #[test]
    fn should_present_surface_paces_no_vsync_without_altering_vsync() {
        // Startup initial present always runs even before a frame exists.
        assert!(should_present_surface(
            PresentMode::AutoNoVsync,
            true,
            false,
            None,
            None,
            0,
            None,
        ));
        assert!(!should_present_surface(
            PresentMode::AutoNoVsync,
            false,
            false,
            None,
            None,
            0,
            None,
        ));

        // AutoVsync preserves existing every-frame presentation even with in-flight drawables
        // or unchanged frame ids.
        assert!(should_present_surface(
            PresentMode::AutoVsync,
            false,
            false,
            Some(5),
            Some(5),
            2,
            Some(Duration::from_millis(2)),
        ));

        // AutoNoVsync skips duplicate frames and skips while a previous drawable is unpresented.
        assert!(should_present_surface(
            PresentMode::AutoNoVsync,
            false,
            false,
            Some(6),
            Some(5),
            0,
            Some(Duration::from_millis(2)),
        ));
        assert!(!should_present_surface(
            PresentMode::AutoNoVsync,
            false,
            false,
            Some(5),
            Some(5),
            0,
            Some(Duration::from_millis(2)),
        ));
        assert!(!should_present_surface(
            PresentMode::AutoNoVsync,
            false,
            false,
            Some(6),
            Some(5),
            1,
            Some(Duration::from_millis(4)),
        ));

        // Watchdog allows a retry if the compositor callback was delayed beyond the threshold,
        // or when no recent attempt has been recorded (e.g. right after un-occlusion).
        assert!(should_present_surface(
            PresentMode::AutoNoVsync,
            false,
            false,
            Some(6),
            Some(5),
            1,
            Some(UNPRESENTED_WATCHDOG),
        ));
        assert!(should_present_surface(
            PresentMode::AutoNoVsync,
            false,
            false,
            Some(6),
            Some(5),
            1,
            None,
        ));

        // Reconfigure (resize or present-mode switch) always presents immediately.
        assert!(should_present_surface(
            PresentMode::AutoNoVsync,
            false,
            true,
            Some(5),
            Some(5),
            1,
            Some(Duration::from_millis(1)),
        ));
    }

    #[test]
    fn should_present_overlay_paces_no_vsync_while_keeping_ui_interactive() {
        // Startup initial present and reconfigure always present immediately.
        assert!(should_present_overlay(
            PresentMode::AutoNoVsync,
            true,
            false,
            1,
            Some(Duration::from_millis(1)),
        ));
        assert!(should_present_overlay(
            PresentMode::AutoNoVsync,
            false,
            true,
            1,
            Some(Duration::from_millis(1)),
        ));

        // AutoVsync always presents so display sync continues pacing the Editor loop.
        assert!(should_present_overlay(
            PresentMode::AutoVsync,
            false,
            false,
            2,
            Some(Duration::from_millis(2)),
        ));

        // AutoNoVsync presents whenever no drawable is awaiting presentation (including Edit Mode
        // or paused Play Mode when no new engine frame arrived).
        assert!(should_present_overlay(
            PresentMode::AutoNoVsync,
            false,
            false,
            0,
            Some(Duration::from_millis(2)),
        ));

        // AutoNoVsync skips while a previously presented drawable is still awaiting compositor
        // presentation within UNPRESENTED_WATCHDOG, preventing CAMetalLayer nextDrawable stalls.
        assert!(!should_present_overlay(
            PresentMode::AutoNoVsync,
            false,
            false,
            1,
            Some(Duration::from_millis(4)),
        ));

        // Watchdog expiry or un-occlusion reset (`since_last_present == None`) resumes presenting.
        assert!(should_present_overlay(
            PresentMode::AutoNoVsync,
            false,
            false,
            1,
            Some(UNPRESENTED_WATCHDOG),
        ));
        assert!(should_present_overlay(
            PresentMode::AutoNoVsync,
            false,
            false,
            1,
            None,
        ));
    }

    #[cfg(target_os = "macos")]
    fn open_metal_test_device() -> (wgpu::Instance, wgpu::Adapter, wgpu::Device, wgpu::Queue) {
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor::new_without_display_handle());
        let adapter = device::block_on(instance.request_adapter(&wgpu::RequestAdapterOptions {
            power_preference: wgpu::PowerPreference::HighPerformance,
            compatible_surface: None,
            force_fallback_adapter: false,
            ..Default::default()
        }))
        .expect("request Metal adapter");
        let (device, queue) =
            device::block_on(adapter.request_device(&wgpu::DeviceDescriptor::default()))
                .expect("request Metal device");
        (instance, adapter, device, queue)
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn metal_surface_present_mode_transitions_resize_and_unpresented_tracking() {
        use objc2::rc::{Retained, autoreleasepool};
        use objc2::runtime::{AnyClass, AnyObject};

        let _guard = gpu_test_lock();
        let (instance, adapter, device, queue) = open_metal_test_device();

        autoreleasepool(|_| {
            let cls = AnyClass::get(c"CAMetalLayer").expect("CAMetalLayer class");
            // SAFETY: `+[CAMetalLayer new]` returns a retained CAMetalLayer instance.
            let layer: Retained<AnyObject> = unsafe { objc2::msg_send![cls, new] };
            // SAFETY: `layer` is a valid `CAMetalLayer` retained for the duration of this test;
            // `create_surface_unsafe` retains it internally via `Surface::from_layer`.
            let surface = unsafe {
                instance.create_surface_unsafe(wgpu::SurfaceTargetUnsafe::CoreAnimationLayer(
                    Retained::as_ptr(&layer) as *mut std::ffi::c_void,
                ))
            }
            .expect("create Metal surface from CAMetalLayer");

            let caps = surface.get_capabilities(&adapter);
            assert!(
                caps.present_modes.contains(&wgpu::PresentMode::Fifo),
                "Metal must support Fifo"
            );
            assert!(
                caps.present_modes.contains(&wgpu::PresentMode::Immediate),
                "macOS Metal must support Immediate (displaySyncEnabled = NO)"
            );
            let format = select_surface_format(&caps.formats).expect("surface format");

            let mut config = wgpu::SurfaceConfiguration {
                usage: wgpu::TextureUsages::RENDER_ATTACHMENT,
                format,
                width: 64,
                height: 64,
                present_mode: resolve_present_mode(PresentMode::AutoVsync, &caps.present_modes),
                desired_maximum_frame_latency: 2,
                alpha_mode: wgpu::CompositeAlphaMode::Auto,
                view_formats: Vec::new(),
                color_space: wgpu::SurfaceColorSpace::Auto,
            };

            // AutoVsync -> Fifo: displaySyncEnabled=true, allowsNextDrawableTimeout=false,
            // maximumDrawableCount=3.
            surface.configure(&device, &config);
            let (display_sync, allows_timeout, max_drawables): (bool, bool, usize) = unsafe {
                (
                    objc2::msg_send![&*layer, displaySyncEnabled],
                    objc2::msg_send![&*layer, allowsNextDrawableTimeout],
                    objc2::msg_send![&*layer, maximumDrawableCount],
                )
            };
            assert!(display_sync, "Fifo must enable displaySyncEnabled");
            assert!(
                !allows_timeout,
                "Fifo must keep allowsNextDrawableTimeout=false"
            );
            assert_eq!(max_drawables, 3, "latency 2 must set 3 drawables");

            // Transition AutoVsync -> AutoNoVsync (Immediate): displaySyncEnabled=false,
            // allowsNextDrawableTimeout=true.
            config.present_mode =
                resolve_present_mode(PresentMode::AutoNoVsync, &caps.present_modes);
            assert_eq!(config.present_mode, wgpu::PresentMode::Immediate);
            surface.configure(&device, &config);
            let (display_sync, allows_timeout): (bool, bool) = unsafe {
                (
                    objc2::msg_send![&*layer, displaySyncEnabled],
                    objc2::msg_send![&*layer, allowsNextDrawableTimeout],
                )
            };
            assert!(!display_sync, "Immediate must disable displaySyncEnabled");
            assert!(
                allows_timeout,
                "Immediate must enable allowsNextDrawableTimeout"
            );

            let unpresented = || -> u32 {
                // SAFETY: Read-only atomic query on the Metal HAL surface.
                unsafe { surface.as_hal::<wgpu::hal::api::Metal>() }
                    .expect("Metal HAL surface")
                    .unpresented_drawables()
            };
            assert_eq!(unpresented(), 0);

            // Present one drawable on the standalone layer and verify `addPresentedHandler`
            // tracks it and never stalls pacing when gated by `should_present_surface`.
            let frame = match surface.get_current_texture() {
                wgpu::CurrentSurfaceTexture::Success(tex)
                | wgpu::CurrentSurfaceTexture::Suboptimal(tex) => tex,
                other => panic!("expected standalone CAMetalLayer drawable, got {other:?}"),
            };
            let encoder = device.create_command_encoder(&wgpu::CommandEncoderDescriptor {
                label: Some("metal present pacing test"),
            });
            queue.submit([encoder.finish()]);
            queue.present(frame);

            // Wait briefly for the standalone layer's `addPresentedHandler` callback to fire.
            let deadline = Instant::now() + Duration::from_millis(500);
            while unpresented() > 0 && Instant::now() < deadline {
                let _ = device.poll(wgpu::PollType::Poll);
                std::thread::sleep(Duration::from_millis(1));
            }
            assert_eq!(
                unpresented(),
                0,
                "MTLDrawable::addPresentedHandler must release unpresented_drawables back to 0"
            );

            // Resize reconfigure + transition back to AutoVsync must succeed cleanly and keep
            // `unpresented_drawables == 0`.
            config.width = 128;
            config.height = 96;
            config.present_mode = resolve_present_mode(PresentMode::AutoVsync, &caps.present_modes);
            surface.configure(&device, &config);
            let display_sync_after: bool = unsafe { objc2::msg_send![&*layer, displaySyncEnabled] };
            assert!(display_sync_after, "AutoVsync transition must restore sync");
            assert_eq!(unpresented(), 0);

            // Sustained AutoNoVsync pacing loop: switch back to Immediate and run 120 rapid
            // frames gated by `should_present_surface` + `unpresented_drawables()`. Even if a
            // drawable is in flight, no frame blocks on `nextDrawable`, and every completed
            // present drains cleanly back to 0.
            config.present_mode =
                resolve_present_mode(PresentMode::AutoNoVsync, &caps.present_modes);
            surface.configure(&device, &config);
            let mut last_presented_frame = None;
            let mut last_present_attempt = None;
            let mut presented_count = 0u32;
            let loop_start = Instant::now();
            for frame_id in 1..=120u64 {
                let since = last_present_attempt.map(|t: Instant| t.elapsed());
                if should_present_surface(
                    PresentMode::AutoNoVsync,
                    false,
                    false,
                    Some(frame_id),
                    last_presented_frame,
                    unpresented(),
                    since,
                ) {
                    last_present_attempt = Some(Instant::now());
                    let tex = match surface.get_current_texture() {
                        wgpu::CurrentSurfaceTexture::Success(tex)
                        | wgpu::CurrentSurfaceTexture::Suboptimal(tex) => tex,
                        other => panic!("unexpected surface acquire result: {other:?}"),
                    };
                    let enc = device.create_command_encoder(&Default::default());
                    queue.submit([enc.finish()]);
                    queue.present(tex);
                    last_presented_frame = Some(frame_id);
                    presented_count += 1;
                }
            }
            assert!(
                presented_count >= 1,
                "AutoNoVsync pacing loop must present at least one frame"
            );
            assert!(
                loop_start.elapsed() < Duration::from_secs(2),
                "AutoNoVsync pacing loop must complete without nextDrawable stalls"
            );
            let drain_deadline = Instant::now() + Duration::from_millis(500);
            while unpresented() > 0 && Instant::now() < drain_deadline {
                let _ = device.poll(wgpu::PollType::Poll);
                std::thread::sleep(Duration::from_millis(1));
            }
            assert_eq!(
                unpresented(),
                0,
                "all presented drawables must drain unpresented_drawables back to 0"
            );
        });
    }

    #[test]
    fn published_blit_shader_mode_encodes_alpha8_r8_flag_and_preserves_controls() {
        // Alpha8 stored in 1-byte R8Unorm sets the +16 flag on mode.w so fs_blit reads alpha
        // from .r instead of sampling red-on-black (a, 0, 0, 1).
        assert_eq!(
            published_blit_shader_mode(false, false, false, true, 6),
            [0.0, 0.0, 0.0, 23.0],
            "Alpha8 premultiplied UI blit (channel_mask=6) must set mode.w = 7 + 16"
        );
        assert_eq!(
            published_blit_shader_mode(true, true, true, true, 0),
            [1.0, 1.0, 1.0, 17.0],
            "Alpha8 checkerboard preview (channel_mask=0) must set mode.w = 1 + 16"
        );
        assert_eq!(
            published_blit_shader_mode(false, false, false, true, 5),
            [0.0, 0.0, 0.0, 22.0],
            "Alpha8 alpha-channel view (channel_mask=5) must set mode.w = 6 + 16"
        );

        // Control: regular R8 or RGBA32 textures (alpha_only_r8 = false) keep mode.w in 1..=7.
        assert_eq!(
            published_blit_shader_mode(false, false, false, false, 6),
            [0.0, 0.0, 0.0, 7.0],
            "non-Alpha8 premultiplied UI blit must keep mode.w = 7"
        );
        assert_eq!(
            published_blit_shader_mode(true, false, true, false, 1),
            [1.0, 0.0, 1.0, 2.0],
            "non-Alpha8 RGB preview must keep mode.w = 2"
        );
        // Out-of-range channel masks clamp cleanly to 6.
        assert_eq!(
            published_blit_shader_mode(false, true, false, true, 99),
            [0.0, 1.0, 0.0, 23.0],
        );
        assert_eq!(
            published_blit_shader_mode(false, true, false, false, 99),
            [0.0, 1.0, 0.0, 7.0],
        );
    }

    #[cfg(target_os = "macos")]
    #[test]
    fn metal_queue_signal_event_is_isolated_per_thread() {
        use objc2_metal::{MTLDevice, MTLSharedEvent};

        let _guard = gpu_test_lock();
        let (_instance, _adapter, device, queue) = open_metal_test_device();

        let raw_device = unsafe { device.as_hal::<wgpu::hal::api::Metal>() }
            .expect("Metal device")
            .raw_device()
            .clone();
        let event = raw_device.newSharedEvent().expect("newSharedEvent");

        // Stage a signal on the current thread (simulating `Unbound Render`).
        unsafe { queue.as_hal::<wgpu::hal::api::Metal>() }
            .expect("Metal queue")
            .add_signal_event(event.clone(), 42);

        // Submit from another thread (simulating Main Thread `Presenter::present_surface`).
        let other_device = device.clone();
        let other_queue = queue.clone();
        std::thread::spawn(move || {
            let enc = other_device.create_command_encoder(&Default::default());
            other_queue.submit([enc.finish()]);
            let _ = other_device.poll(wgpu::PollType::wait_indefinitely());
        })
        .join()
        .expect("worker thread");

        // The other thread's submit must NOT have stolen our staged signal!
        assert_eq!(
            event.signaledValue(),
            0,
            "concurrent submit on another thread must not steal staged signal_event"
        );

        // Submitting on the staging thread drains and signals the event.
        let enc = device.create_command_encoder(&Default::default());
        queue.submit([enc.finish()]);
        let _ = device.poll(wgpu::PollType::wait_indefinitely());
        assert_eq!(
            event.signaledValue(),
            42,
            "staging thread's own submit must signal the staged event"
        );
    }
}
