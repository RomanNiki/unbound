//! Platform-neutral `wgpu::Surface` presenter shared across Desktop, Android, and iOS.
//!
//! Owns the swapchain `wgpu::Surface` (optional when suspended on mobile), surface configuration,
//! present blit pipeline/bind-group cache, and swapchain loss/resize recovery without depending on
//! `winit` or any platform windowing crate.

use crate::{
    device::RenderResources, executor::Presented, pipelines::Pipelines,
    vulkan_pipeline_cache::VulkanPipelineCache,
};
use anyhow::Context;
use std::sync::Arc;

/// Vertical sync presentation policy for a swapchain surface.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PresentMode {
    AutoVsync,
    AutoNoVsync,
}

/// Platform-neutral `wgpu::Surface` presenter supporting resize, suspend/resume, and zero-alloc
/// steady-state presentation of [`Presented`] frames produced by [`crate::executor::UnityRenderer`].
pub struct SurfacePresenter {
    adapter: wgpu::Adapter,
    device: wgpu::Device,
    queue: wgpu::Queue,
    surface: Option<wgpu::Surface<'static>>,
    config: wgpu::SurfaceConfiguration,
    view_format: wgpu::TextureFormat,
    overlay_format: wgpu::TextureFormat,
    present_mode: PresentMode,
    surface_dirty: bool,
    is_gles: bool,
    last_presented_frame: Option<u64>,
    pipeline_cache: Option<Arc<VulkanPipelineCache>>,
    pipelines: Pipelines,
    sampler: wgpu::Sampler,
    /// Per output kind (non-sRGB, sRGB): the present mode parameters uniform buffer.
    params: [Option<wgpu::Buffer>; 2],
    /// Last uploaded `present_mode` bits per output kind so steady-state frames skip `write_buffer`.
    params_bits: [Option<[u32; 4]>; 2],
    /// Cached present bind groups indexed by screen ring slot so steady-state frames skip allocation.
    present_groups: [Option<(wgpu::TextureView, wgpu::Buffer, wgpu::BindGroup)>; 3],
}

impl Drop for SurfacePresenter {
    fn drop(&mut self) {
        #[cfg(all(feature = "desktop", target_os = "macos"))]
        crate::metal_pso_cache::flush_device(&self.device);
        if let Some(cache) = self.pipeline_cache.as_ref() {
            cache.flush_shutdown();
        }
    }
}

impl SurfacePresenter {
    /// Creates a presenter bound to an already-created `wgpu::Surface<'static>` (from `winit`,
    /// Android `ANativeWindow`, or iOS `CAMetalLayer`).
    pub fn new(
        resources: &RenderResources,
        surface: wgpu::Surface<'static>,
        physical_size: (u32, u32),
        present_mode: PresentMode,
    ) -> anyhow::Result<Self> {
        let (config, view_format, overlay_format) = configure_surface(
            &resources.adapter,
            &resources.device,
            &surface,
            physical_size,
            present_mode,
        )?;
        let sampler = resources.device.create_sampler(&wgpu::SamplerDescriptor {
            label: Some("unbound present"),
            mag_filter: wgpu::FilterMode::Linear,
            min_filter: wgpu::FilterMode::Linear,
            ..Default::default()
        });
        let pipelines = Pipelines::new(&resources.device, resources.pipeline_cache.clone());
        let is_gles = resources.adapter.get_info().backend == wgpu::Backend::Gl;
        Ok(Self {
            adapter: resources.adapter.clone(),
            device: resources.device.clone(),
            queue: resources.queue.clone(),
            surface: Some(surface),
            config,
            view_format,
            overlay_format,
            present_mode,
            surface_dirty: false,
            is_gles,
            last_presented_frame: None,
            pipeline_cache: resources.pipeline_cache.clone(),
            pipelines,
            sampler,
            params: [None, None],
            params_bits: [None, None],
            present_groups: [None, None, None],
        })
    }

    pub fn has_surface(&self) -> bool {
        self.surface.is_some()
    }

    pub fn surface_size(&self) -> (u32, u32) {
        (self.config.width, self.config.height)
    }

    pub fn view_format(&self) -> wgpu::TextureFormat {
        self.view_format
    }

    pub fn overlay_format(&self) -> wgpu::TextureFormat {
        self.overlay_format
    }

    pub fn present_mode(&self) -> PresentMode {
        self.present_mode
    }

    pub fn set_present_mode(&mut self, mode: PresentMode) {
        if self.present_mode == mode {
            return;
        }
        self.present_mode = mode;
        if let Some(surface) = &self.surface {
            let caps = surface.get_capabilities(&self.adapter);
            let resolved = resolve_present_mode(mode, &caps.present_modes);
            if self.config.present_mode != resolved {
                self.config.present_mode = resolved;
                self.surface_dirty = true;
            }
        }
    }

    /// Updates the configured swapchain dimensions; reconfigured lazily before the next acquire.
    pub fn resize(&mut self, width: u32, height: u32) {
        let w = width.max(1);
        let h = height.max(1);
        if self.config.width != w || self.config.height != h {
            self.config.width = w;
            self.config.height = h;
            self.surface_dirty = true;
        }
    }

    /// Releases the platform swapchain surface (e.g. Android `onPause` / surface destruction)
    /// while preserving the `wgpu::Device`, `wgpu::Queue`, and cached present pipelines.
    pub fn suspend_surface(&mut self) {
        self.surface = None;
        self.surface_dirty = false;
        self.present_groups = [None, None, None];
    }

    /// Re-attaches a fresh platform surface after [`Self::suspend_surface`] without rebuilding
    /// the GPU device or losing uploaded textures, meshes, or compiled pipelines.
    pub fn recreate_surface(
        &mut self,
        surface: wgpu::Surface<'static>,
        physical_size: (u32, u32),
    ) -> anyhow::Result<()> {
        let (config, view_format, overlay_format) = configure_surface(
            &self.adapter,
            &self.device,
            &surface,
            physical_size,
            self.present_mode,
        )?;
        self.surface = Some(surface);
        self.config = config;
        self.view_format = view_format;
        self.overlay_format = overlay_format;
        self.surface_dirty = false;
        self.present_groups = [None, None, None];
        Ok(())
    }

    /// Acquires the next swapchain texture, blits `frame` (or clears black if `None`), invokes
    /// `on_surface_texture` (for platform hooks such as `window.pre_present_notify()` or native
    /// plugin frame scopes), and presents. Returns `true` if a swapchain frame was presented.
    pub fn present_frame(
        &mut self,
        frame: Option<&Presented>,
        on_before_present: impl FnOnce(&wgpu::Texture),
    ) -> bool {
        if self.surface.is_none() {
            return false;
        }
        if self.surface_dirty {
            if let Some(surface) = &self.surface {
                surface.configure(&self.device, &self.config);
            }
            self.surface_dirty = false;
        }
        let Some(surface_texture) = self.acquire_surface_texture() else {
            return false;
        };
        let view_format = self.view_format;
        let device = self.device.clone();
        let mut do_submit = || {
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
                let mode = present_mode_uniform(frame, srgb);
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
                        let bg = create_present_bind_group(
                            &self.device,
                            &self.pipelines.blit_layout,
                            &self.sampler,
                            frame,
                            &params,
                        );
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
        };
        if self.is_gles {
            device.with_gles_context_pinned(do_submit);
        } else {
            do_submit();
        }
        on_before_present(&surface_texture.texture);
        self.queue.present(surface_texture);
        self.last_presented_frame = frame.map(|f| f.frame);
        true
    }

    fn acquire_surface_texture(&mut self) -> Option<wgpu::SurfaceTexture> {
        let surface = self.surface.as_ref()?;
        match surface.get_current_texture() {
            wgpu::CurrentSurfaceTexture::Success(t) => Some(t),
            wgpu::CurrentSurfaceTexture::Suboptimal(t) => {
                self.surface_dirty = true;
                Some(t)
            }
            wgpu::CurrentSurfaceTexture::Outdated | wgpu::CurrentSurfaceTexture::Lost => {
                surface.configure(&self.device, &self.config);
                match surface.get_current_texture() {
                    wgpu::CurrentSurfaceTexture::Success(t)
                    | wgpu::CurrentSurfaceTexture::Suboptimal(t) => Some(t),
                    other => {
                        tracing::debug!("swap chain recovery skipped frame: {other:?}");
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
}

fn configure_surface(
    adapter: &wgpu::Adapter,
    device: &wgpu::Device,
    surface: &wgpu::Surface<'static>,
    physical_size: (u32, u32),
    present_mode: PresentMode,
) -> anyhow::Result<(
    wgpu::SurfaceConfiguration,
    wgpu::TextureFormat,
    wgpu::TextureFormat,
)> {
    let caps = surface.get_capabilities(adapter);
    let format = select_surface_format(&caps.formats)?;
    let (view_format, overlay_format) =
        surface_views(format, adapter.get_downlevel_capabilities().flags);
    let view_formats = [view_format, overlay_format]
        .into_iter()
        .filter(|f| *f != format)
        .collect();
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
    surface.configure(device, &config);
    Ok((config, view_format, overlay_format))
}

/// Chooses the render and overlay texture view formats for a surface format.
pub fn surface_views(
    format: wgpu::TextureFormat,
    flags: wgpu::DownlevelFlags,
) -> (wgpu::TextureFormat, wgpu::TextureFormat) {
    if flags.contains(wgpu::DownlevelFlags::SURFACE_VIEW_FORMATS) {
        (format.add_srgb_suffix(), format.remove_srgb_suffix())
    } else {
        (format, format)
    }
}

/// Selects the preferred sRGB 8-bit swapchain format, or the first supported format.
pub fn select_surface_format(
    formats: &[wgpu::TextureFormat],
) -> anyhow::Result<wgpu::TextureFormat> {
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

/// Resolves a [`PresentMode`] against the modes reported by the platform surface.
pub fn resolve_present_mode(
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

/// Allocates the 16-byte uniform buffer for the present blit shader.
pub fn present_params(device: &wgpu::Device) -> wgpu::Buffer {
    device.create_buffer(&wgpu::BufferDescriptor {
        label: Some("unbound present params"),
        size: 16,
        usage: wgpu::BufferUsages::UNIFORM | wgpu::BufferUsages::COPY_DST,
        mapped_at_creation: false,
    })
}

/// Computes the 4-float uniform passed to the present blit shader.
pub fn present_mode_uniform(frame: &Presented, srgb: bool) -> [f32; 4] {
    [
        if frame.color_space == 0 { 1.0 } else { 0.0 },
        if srgb { 1.0 } else { 0.0 },
        if frame.top_down { 1.0 } else { 0.0 },
        0.0,
    ]
}

/// Creates a bind group for blitting `frame` using `layout`, `sampler`, and `params`.
pub fn create_present_bind_group(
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

/// Viewport rectangle `[x, y, width, height]` inside `output` pixels: the whole output, or a
/// centered letterboxed/pillarboxed fixed Game view.
pub fn presentation_rect(
    output: (u32, u32),
    screen: (u32, u32),
    fixed_game_view: bool,
) -> [f32; 4] {
    let ow = output.0.max(1) as f32;
    let oh = output.1.max(1) as f32;
    if !fixed_game_view || screen.0 == 0 || screen.1 == 0 {
        return [0.0, 0.0, ow, oh];
    }
    let sw = screen.0 as f32;
    let sh = screen.1 as f32;
    let scale = (ow / sw).min(oh / sh);
    let w = (sw * scale).min(ow);
    let h = (sh * scale).min(oh);
    [(ow - w) * 0.5, (oh - h) * 0.5, w, h]
}

/// Issues the full-screen triangle present blit pass inside `pass`.
pub fn draw_present(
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn surface_format_prefers_srgb_and_falls_back_to_first() {
        assert_eq!(
            select_surface_format(&[
                wgpu::TextureFormat::Rgba8Unorm,
                wgpu::TextureFormat::Bgra8UnormSrgb,
            ])
            .unwrap(),
            wgpu::TextureFormat::Bgra8UnormSrgb
        );
        assert_eq!(
            select_surface_format(&[wgpu::TextureFormat::Rgba16Float]).unwrap(),
            wgpu::TextureFormat::Rgba16Float
        );
        assert!(select_surface_format(&[]).is_err());
    }

    #[test]
    fn present_mode_resolves_for_mobile_and_desktop() {
        assert_eq!(
            resolve_present_mode(PresentMode::AutoVsync, &[wgpu::PresentMode::Fifo]),
            wgpu::PresentMode::Fifo
        );
        assert_eq!(
            resolve_present_mode(
                PresentMode::AutoNoVsync,
                &[wgpu::PresentMode::Fifo, wgpu::PresentMode::Mailbox]
            ),
            wgpu::PresentMode::Mailbox
        );
        assert_eq!(
            resolve_present_mode(PresentMode::AutoNoVsync, &[]),
            wgpu::PresentMode::Fifo
        );
    }

    #[test]
    fn surface_views_respect_downlevel_flag() {
        assert_eq!(
            surface_views(
                wgpu::TextureFormat::Bgra8UnormSrgb,
                wgpu::DownlevelFlags::SURFACE_VIEW_FORMATS
            ),
            (
                wgpu::TextureFormat::Bgra8UnormSrgb,
                wgpu::TextureFormat::Bgra8Unorm
            )
        );
        assert_eq!(
            surface_views(
                wgpu::TextureFormat::Rgba8Unorm,
                wgpu::DownlevelFlags::empty()
            ),
            (
                wgpu::TextureFormat::Rgba8Unorm,
                wgpu::TextureFormat::Rgba8Unorm
            )
        );
    }
}
