//! The Vulkan device's plugin interface (`IUnityGraphicsVulkan`, `IUnityGraphicsVulkanV2`): the
//! renderer's own instance, device and queue, and in rendering callbacks a command buffer the
//! plugin records into, as the Unity 6000.0.71f1 Editor gives them on Vulkan
//! (tests/projects/nativegfx `Reference/unity-6000.0.71f1/vulkan.jsonl`).
//!
//! A callback runs where it is in the stream: the work before it has been submitted; the plugin
//! records into secondary command buffers that the renderer executes in a command buffer of its
//! own, submitted before the work after it. Every texture a plugin can reach (those whose native
//! pointer it was given, render textures for texture IDs and render buffer pointers, the current
//! target) is first put in a resting layout by wgpu (`transition_resources`). `AccessTexture`
//! and its kin record the barrier from the layout each subresource is in to the one the plugin
//! asks for, and the barriers back are recorded after the callback, so wgpu's own tracking stays
//! right. The plugin's commands are ordered with everything around them by full memory barriers.
//!
//! With `kUnityVulkanRenderPass_EnsureInside` the callback runs inside a render pass over the
//! current render texture target's attachments (loaded and stored, a multisampled color resolved
//! into its texture), with its viewport and scissor set; a DontCare event does where the stream
//! is inside a camera's pass. As the interface defines, `EnsureOutsideRenderPass` ends the pass,
//! `EnsureInsideRenderPass` begins it again, and a barrier for resource access inside the pass
//! is recorded between two passes (the callback stays inside, as in the Editor); each change
//! starts a new command buffer (the recording state is invalidated then). Not
//! supported (logged once, the call answers false or null): intercepting Vulkan's functions,
//! intercepting its initialization (answered as too late, unlogged: the device is made before
//! any plugin loads, preloaded ones too), queue access (`AccessQueue`, events configured for it, which are
//! skipped), swapchain configuration, `Recreate` access, and a render pass over the screen or
//! several colors (EnsureInside events are then skipped).
use super::UnityRenderer;
use crate::commands::PluginCall;
use ash::vk;
use std::collections::HashMap;
use std::ffi::{c_char, c_void};
use std::sync::{Arc, Mutex};
use unbound_plugin_api as plugin_api;
use unbound_plugin_api::vulkan::{
    EventConfig, IUnityGraphicsVulkan, IUnityGraphicsVulkanV2, InitCallback, QueueCallback,
    UnityVulkanBuffer, UnityVulkanImage, UnityVulkanInstance, UnityVulkanRecordingState,
    render_pass_precondition::{DONT_CARE, ENSURE_INSIDE},
    resource_access::{
        OBSERVE_ONLY as ACCESS_OBSERVE_ONLY, PIPELINE_BARRIER as ACCESS_PIPELINE_BARRIER,
    },
};
use wgpu::hal::api::Vulkan;

const V1_FUNCTIONS: IUnityGraphicsVulkan = IUnityGraphicsVulkan {
    intercept_initialization,
    intercept_vulkan_api,
    configure_event,
    instance,
    command_recording_state,
    access_texture,
    access_render_buffer_texture,
    access_render_buffer_resolve_texture,
    access_buffer,
    ensure_outside_render_pass,
    ensure_inside_render_pass,
    access_queue,
    configure_swapchain,
    access_texture_by_id,
};
static V1: IUnityGraphicsVulkan = V1_FUNCTIONS;
static V2: IUnityGraphicsVulkanV2 = IUnityGraphicsVulkanV2 {
    v1: V1_FUNCTIONS,
    add_intercept_initialization,
    remove_intercept_initialization,
};

/// Offers both interfaces to plugins (the Vulkan device's).
pub fn provide_interfaces() {
    plugin_api::provide(plugin_api::guid::GRAPHICS_VULKAN, &V1 as *const _ as usize);
    plugin_api::provide(
        plugin_api::guid::GRAPHICS_VULKAN_V2,
        &V2 as *const _ as usize,
    );
}

/// The interfaces on a device that is not Vulkan. The OpenGL Core Editor answers both there
/// (tests/projects/nativegfx `interface.IUnityGraphicsVulkan`). Asking them to intercept the
/// device's initialization or a Vulkan function, or to configure the swapchain, answers no
/// (`profiler.load` `vulkan.elsewhere`), and so it does here. What needs the device ends the
/// Editor there (measured: `Instance`, `CommandRecordingState`, `ConfigureEvent`, the render
/// pass calls); here such a call is an error in the script log and gives nothing.
mod elsewhere {
    use super::*;

    /// `LogType.Error`.
    const LOG_ERROR: i32 = 0;

    fn refuse(function: &str) {
        plugin_api::log(
            LOG_ERROR,
            &format!(
                "IUnityGraphicsVulkan.{function} was called on a graphics device that is not Vulkan (check IUnityGraphics.GetRenderer first): nothing is done"
            ),
        );
    }

    unsafe extern "C" fn intercept_initialization(_: InitCallback, _: *mut c_void) -> bool {
        false
    }

    unsafe extern "C" fn add_intercept_initialization(
        _: InitCallback,
        _: *mut c_void,
        _: i32,
    ) -> bool {
        false
    }

    unsafe extern "C" fn remove_intercept_initialization(_: InitCallback) -> bool {
        false
    }

    unsafe extern "C" fn intercept_vulkan_api(
        _: *const c_char,
        _: vk::PFN_vkVoidFunction,
    ) -> vk::PFN_vkVoidFunction {
        None
    }

    unsafe extern "C" fn configure_event(_: i32, _: *const EventConfig) {
        refuse("ConfigureEvent");
    }

    unsafe extern "C" fn instance() -> UnityVulkanInstance {
        refuse("Instance");
        UnityVulkanInstance::default()
    }

    unsafe extern "C" fn command_recording_state(
        _: *mut UnityVulkanRecordingState,
        _: i32,
    ) -> bool {
        refuse("CommandRecordingState");
        false
    }

    unsafe extern "C" fn access_texture(
        _: *mut c_void,
        _: *const vk::ImageSubresource,
        _: vk::ImageLayout,
        _: vk::PipelineStageFlags,
        _: vk::AccessFlags,
        _: i32,
        _: *mut UnityVulkanImage,
    ) -> bool {
        refuse("AccessTexture, AccessRenderBufferTexture or AccessRenderBufferResolveTexture");
        false
    }

    unsafe extern "C" fn access_buffer(
        _: *mut c_void,
        _: vk::PipelineStageFlags,
        _: vk::AccessFlags,
        _: i32,
        _: *mut UnityVulkanBuffer,
    ) -> bool {
        refuse("AccessBuffer");
        false
    }

    unsafe extern "C" fn ensure_outside_render_pass() {
        refuse("EnsureOutsideRenderPass");
    }

    unsafe extern "C" fn ensure_inside_render_pass() {
        refuse("EnsureInsideRenderPass");
    }

    unsafe extern "C" fn access_queue(_: QueueCallback, _: i32, _: *mut c_void, _: bool) {
        refuse("AccessQueue");
    }

    unsafe extern "C" fn configure_swapchain(_: *const c_void) -> bool {
        false
    }

    unsafe extern "C" fn access_texture_by_id(
        _: u32,
        _: *const vk::ImageSubresource,
        _: vk::ImageLayout,
        _: vk::PipelineStageFlags,
        _: vk::AccessFlags,
        _: i32,
        _: *mut UnityVulkanImage,
    ) -> bool {
        refuse("AccessTextureByID");
        false
    }

    const V1_FUNCTIONS: IUnityGraphicsVulkan = IUnityGraphicsVulkan {
        intercept_initialization,
        intercept_vulkan_api,
        configure_event,
        instance,
        command_recording_state,
        access_texture,
        access_render_buffer_texture: access_texture,
        access_render_buffer_resolve_texture: access_texture,
        access_buffer,
        ensure_outside_render_pass,
        ensure_inside_render_pass,
        access_queue,
        configure_swapchain,
        access_texture_by_id,
    };
    pub(super) static V1: IUnityGraphicsVulkan = V1_FUNCTIONS;
    pub(super) static V2: IUnityGraphicsVulkanV2 = IUnityGraphicsVulkanV2 {
        v1: V1_FUNCTIONS,
        add_intercept_initialization,
        remove_intercept_initialization,
    };
}

/// Offers both interfaces on a device that is not Vulkan: there, but of no use
/// ([`elsewhere`]).
pub fn provide_interfaces_elsewhere() {
    plugin_api::provide(
        plugin_api::guid::GRAPHICS_VULKAN,
        &elsewhere::V1 as *const _ as usize,
    );
    plugin_api::provide(
        plugin_api::guid::GRAPHICS_VULKAN_V2,
        &elsewhere::V2 as *const _ as usize,
    );
}

/// An image a plugin can reach: what `AccessTexture` reports and the layout it rests in.
#[derive(Clone, Copy)]
struct ImageEntry {
    image: vk::Image,
    resting: vk::ImageLayout,
    aspect: vk::ImageAspectFlags,
    usage: vk::ImageUsageFlags,
    format: vk::Format,
    extent: vk::Extent3D,
    image_type: vk::ImageType,
    samples: vk::SampleCountFlags,
    layers: i32,
    mips: i32,
    /// Its wgpu texture among the callback's (put in its resting layout when accessed).
    texture: usize,
}

/// A texture's images: the texture itself, a render target's multisampled color (its color
/// buffer, resolved into the texture) and its depth buffer.
#[derive(Clone, Copy)]
struct TextureImages {
    texture: ImageEntry,
    msaa: Option<ImageEntry>,
    depth: Option<ImageEntry>,
    bind_ms: bool,
}

/// A subresource's layout while a callback runs, and the one it is moved back to.
#[derive(Clone, Copy)]
struct Tracked {
    aspect: vk::ImageAspectFlags,
    current: vk::ImageLayout,
    resting: vk::ImageLayout,
}

/// A plugin render pass over the current target (both cached by the renderer: the handles stay
/// the same while the target does).
#[derive(Clone, Copy)]
struct PluginPass {
    render_pass: vk::RenderPass,
    framebuffer: vk::Framebuffer,
    extent: vk::Extent2D,
}

/// The callback being run: where the plugin records and what it can reach.
struct Scope {
    device: ash::Device,
    pool: vk::CommandPool,
    /// The pass over the current target (None: no target a render pass can begin on) and the
    /// target's images.
    pass: Option<PluginPass>,
    attachments: Vec<vk::Image>,
    /// The secondary command buffers recorded so far, in order, and whether each is recorded
    /// inside the plugin pass (the last one is recording).
    segments: Vec<(vk::CommandBuffer, bool)>,
    frame: u64,
    safe: u64,
    /// By native texture pointer, and by handle (texture IDs, render buffer pointers).
    by_pointer: HashMap<usize, ImageEntry>,
    by_handle: HashMap<u64, TextureImages>,
    buffers: HashMap<u64, (vk::Buffer, u64, vk::BufferUsageFlags)>,
    /// The layouts of subresources accessed, by (image, mip, layer).
    layouts: HashMap<(vk::Image, u32, u32), Tracked>,
    /// Buffers accessed (kept alive until the GPU finished the callback's frame) and textures
    /// (by index; put in their resting layouts before the callback's commands).
    accessed_buffers: Vec<u64>,
    accessed_textures: Vec<usize>,
    /// Those of them accessed for writing.
    written_textures: Vec<usize>,
}

impl Scope {
    /// The command buffer recording and whether it is inside the plugin pass.
    fn current(&self) -> Option<(vk::CommandBuffer, bool)> {
        self.segments.last().copied()
    }

    /// Records from here on inside the plugin pass or outside it, in a new command buffer when
    /// that changes (as `EnsureInsideRenderPass`/`EnsureOutsideRenderPass` and resource access
    /// do: the interface invalidates the recording state then). False when there is no pass to
    /// be inside, or no command buffer.
    fn enter(&mut self, inside: bool) -> bool {
        if let Some((_, current)) = self.current()
            && current == inside
        {
            return true;
        }
        let pass = if inside {
            let Some(pass) = self.pass else {
                return false;
            };
            // The attachments are used in their resting layouts.
            let attachments = std::mem::take(&mut self.attachments);
            if self.restore(Some(&attachments)) {
                warn_locked(
                    "a layout asked for an attachment of the render pass a callback goes back into (it is the attachment's again)",
                );
            }
            self.attachments = attachments;
            Some(pass)
        } else {
            None
        };
        // SAFETY: the pool is the renderer's, used on this thread only.
        let Some(commands) = (unsafe { begin_secondary(&self.device, self.pool, pass) }) else {
            return false;
        };
        if let Some((previous, _)) = self.current() {
            // SAFETY: a command buffer in the recording state.
            let _ = unsafe { self.device.end_command_buffer(previous) };
        }
        self.segments.push((commands, inside));
        true
    }

    /// Moves the accessed subresources of `images` (None: of every image) back to their resting
    /// layouts (recorded outside the pass). Whether any was moved.
    fn restore(&mut self, images: Option<&[vk::Image]>) -> bool {
        let Some((commands, false)) = self.current() else {
            return false;
        };
        let mut barriers = Vec::new();
        for (&(image, mip, layer), tracked) in &mut self.layouts {
            if tracked.current != tracked.resting && images.is_none_or(|i| i.contains(&image)) {
                barriers.push(image_barrier(
                    image,
                    subresources(tracked.aspect, mip, 1, layer, 1),
                    tracked.current,
                    tracked.resting,
                    vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE,
                ));
                tracked.current = tracked.resting;
            }
        }
        if barriers.is_empty() {
            return false;
        }
        // SAFETY: a command buffer in the recording state outside a render pass.
        unsafe {
            self.device.cmd_pipeline_barrier(
                commands,
                vk::PipelineStageFlags::ALL_COMMANDS,
                vk::PipelineStageFlags::ALL_COMMANDS,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &barriers,
            )
        };
        true
    }

    /// Records `record`'s commands outside the pass: inside it, the pass is ended for them and
    /// begun again after, as resource access inside a pass is answered in the Editor (the
    /// recording state is still inside after it: nativegfx `plugin.access.after.camera`). None
    /// without a command buffer.
    fn outside<R>(&mut self, record: impl FnOnce(&mut Self, vk::CommandBuffer) -> R) -> Option<R> {
        let inside = self.current()?.1;
        if !self.enter(false) {
            return None;
        }
        let (commands, _) = self.current()?;
        let result = record(self, commands);
        if inside {
            self.enter(true);
        }
        Some(result)
    }

    /// Records the barrier into `layout` for a `PipelineBarrier` access of `sub` (null: the whole
    /// image), from the layout each subresource is in (outside the pass, see [`Self::outside`]).
    /// False for a subresource the image does not have.
    fn barrier_image(
        &mut self,
        entry: ImageEntry,
        sub: Option<&vk::ImageSubresource>,
        layout: vk::ImageLayout,
        stages: vk::PipelineStageFlags,
        access_flags: vk::AccessFlags,
    ) -> bool {
        let (mips, layers) = match sub {
            Some(sub) => {
                if sub.mip_level >= entry.mips as u32 || sub.array_layer >= entry.layers as u32 {
                    return false;
                }
                (
                    sub.mip_level..sub.mip_level + 1,
                    sub.array_layer..sub.array_layer + 1,
                )
            }
            None => (0..entry.mips as u32, 0..entry.layers as u32),
        };
        self.outside(|scope, commands| {
            scope.record_image_barrier(commands, entry, mips, layers, layout, stages, access_flags)
        })
        .is_some()
    }

    fn record_image_barrier(
        &mut self,
        commands: vk::CommandBuffer,
        entry: ImageEntry,
        mips: std::ops::Range<u32>,
        layers: std::ops::Range<u32>,
        layout: vk::ImageLayout,
        stages: vk::PipelineStageFlags,
        access_flags: vk::AccessFlags,
    ) {
        let mut barriers = Vec::new();
        for mip in mips.clone() {
            for layer in layers.clone() {
                let tracked = self
                    .layouts
                    .entry((entry.image, mip, layer))
                    .or_insert(Tracked {
                        aspect: entry.aspect,
                        current: entry.resting,
                        resting: entry.resting,
                    });
                barriers.push(image_barrier(
                    entry.image,
                    subresources(entry.aspect, mip, 1, layer, 1),
                    tracked.current,
                    layout,
                    access_flags,
                ));
                tracked.current = layout;
            }
        }
        // One barrier for the range when every subresource was in one layout.
        if barriers.len() > 1
            && barriers
                .iter()
                .all(|b| b.old_layout == barriers[0].old_layout)
        {
            let old = barriers[0].old_layout;
            barriers = vec![image_barrier(
                entry.image,
                subresources(
                    entry.aspect,
                    mips.start,
                    mips.len() as u32,
                    layers.start,
                    layers.len() as u32,
                ),
                old,
                layout,
                access_flags,
            )];
        }
        // SAFETY: a command buffer in the recording state outside a render pass.
        unsafe {
            self.device.cmd_pipeline_barrier(
                commands,
                vk::PipelineStageFlags::ALL_COMMANDS,
                stages | vk::PipelineStageFlags::TOP_OF_PIPE,
                vk::DependencyFlags::empty(),
                &[],
                &[],
                &barriers,
            )
        };
    }

    /// Ends the callback's recording: subresources back in their resting layouts, the last
    /// command buffer ended. The command buffers in order, with whether each is inside the pass.
    fn finish(mut self) -> Finished {
        if self.layouts.values().any(|t| t.current != t.resting) {
            if self.enter(false) {
                self.restore(None);
            } else {
                tracing::error!(
                    "Unbound: a Vulkan plugin's images could not be moved back to their layouts"
                );
            }
        }
        if let Some((last, _)) = self.current() {
            // SAFETY: a command buffer in the recording state.
            let _ = unsafe { self.device.end_command_buffer(last) };
        }
        Finished {
            segments: self.segments,
            // A pass made holds its attachments' views.
            pass: self.pass,
            accessed_buffers: self.accessed_buffers,
            accessed_textures: self.accessed_textures,
            written_textures: self.written_textures,
        }
    }
}

/// What a callback recorded (see [`Scope::finish`]).
struct Finished {
    segments: Vec<(vk::CommandBuffer, bool)>,
    pass: Option<PluginPass>,
    accessed_buffers: Vec<u64>,
    accessed_textures: Vec<usize>,
    written_textures: Vec<usize>,
}

fn subresources(
    aspect: vk::ImageAspectFlags,
    mip: u32,
    mips: u32,
    layer: u32,
    layers: u32,
) -> vk::ImageSubresourceRange {
    vk::ImageSubresourceRange {
        aspect_mask: aspect,
        base_mip_level: mip,
        level_count: mips,
        base_array_layer: layer,
        layer_count: layers,
    }
}

fn image_barrier(
    image: vk::Image,
    range: vk::ImageSubresourceRange,
    from: vk::ImageLayout,
    to: vk::ImageLayout,
    access_flags: vk::AccessFlags,
) -> vk::ImageMemoryBarrier<'static> {
    vk::ImageMemoryBarrier::default()
        .src_access_mask(vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE)
        .dst_access_mask(access_flags)
        .old_layout(from)
        .new_layout(to)
        .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
        .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
        .image(image)
        .subresource_range(range)
}

#[derive(Default)]
struct State {
    instance: UnityVulkanInstance,
    configs: HashMap<i32, EventConfig>,
    scope: Option<Scope>,
    /// Unsupported uses logged once, and those to log when the lock is released.
    warned: Vec<&'static str>,
    to_warn: Vec<&'static str>,
}

impl State {
    /// Logs an unsupported use once (as an error script message), after the lock is released.
    fn warn(&mut self, what: &'static str) {
        if !self.warned.contains(&what) {
            self.warned.push(what);
            self.to_warn.push(what);
        }
    }
}

static STATE: Mutex<Option<State>> = Mutex::new(None);

/// Runs `f` on the interface's state; what it warns of is logged once the lock is released (a
/// log message may reach scripts, which may call the interface again).
fn with_state<R>(f: impl FnOnce(&mut State) -> R) -> R {
    let (result, warnings) = {
        let mut guard = STATE.lock().unwrap_or_else(|p| p.into_inner());
        let state = guard.get_or_insert_with(State::default);
        let result = f(state);
        for what in PENDING.with(|p| std::mem::take(&mut *p.borrow_mut())) {
            state.warn(what);
        }
        (result, std::mem::take(&mut state.to_warn))
    };
    for what in warnings {
        plugin_api::log(
            0,
            &format!("Unbound: the Vulkan plugin interface's {what} is not supported"),
        );
    }
    result
}

fn unsupported(what: &'static str) {
    with_state(|s| s.warn(what));
}

/// [`unsupported`] from code that runs under the state's lock (the scope's methods): logged
/// when the lock is released.
fn warn_locked(what: &'static str) {
    PENDING.with(|p| p.borrow_mut().push(what));
}

thread_local! {
    static PENDING: std::cell::RefCell<Vec<&'static str>> =
        const { std::cell::RefCell::new(Vec::new()) };
}

/// The device exists before any plugin loads, preloaded ones too: too late, the interface's own
/// answer for plugins loaded by scripts (nativegfx `plugin.intercept.late`).
unsafe extern "C" fn intercept_initialization(_: InitCallback, _: *mut c_void) -> bool {
    false
}

unsafe extern "C" fn add_intercept_initialization(_: InitCallback, _: *mut c_void, _: i32) -> bool {
    false
}

unsafe extern "C" fn remove_intercept_initialization(_: InitCallback) -> bool {
    false
}

unsafe extern "C" fn intercept_vulkan_api(
    _: *const c_char,
    _: vk::PFN_vkVoidFunction,
) -> vk::PFN_vkVoidFunction {
    unsupported("InterceptVulkanAPI");
    None
}

unsafe extern "C" fn configure_event(id: i32, config: *const EventConfig) {
    // SAFETY: the plugin passes its configuration (or null).
    let Some(config) = (unsafe { config.as_ref() }).copied() else {
        return;
    };
    with_state(|s| s.configs.insert(id, config));
}

/// The device's handles: set when the renderer opens the device, which is before any system
/// runs, so before scripts load or preload a plugin.
unsafe extern "C" fn instance() -> UnityVulkanInstance {
    with_state(|s| s.instance)
}

unsafe extern "C" fn command_recording_state(
    out: *mut UnityVulkanRecordingState,
    _queue_access: i32,
) -> bool {
    // SAFETY: the plugin passes where to write (or null).
    let Some(out) = (unsafe { out.as_mut() }) else {
        return false;
    };
    *out = UnityVulkanRecordingState {
        sub_pass_index: -1,
        ..Default::default()
    };
    with_state(|s| {
        let Some(scope) = &s.scope else {
            return false;
        };
        let Some((commands, inside)) = scope.current() else {
            return false;
        };
        let pass = scope.pass.filter(|_| inside);
        *out = UnityVulkanRecordingState {
            command_buffer: commands,
            command_buffer_level: vk::CommandBufferLevel::SECONDARY,
            render_pass: pass.map_or(vk::RenderPass::null(), |p| p.render_pass),
            framebuffer: pass.map_or(vk::Framebuffer::null(), |p| p.framebuffer),
            // The Editor answers 0 inside a render pass and outside alike (the header says -1
            // outside; measured: nativegfx vulkan.jsonl `plugin.outside.*`).
            sub_pass_index: 0,
            current_frame_number: scope.frame,
            safe_frame_number: scope.safe,
            reserved: [0; 4],
        };
        true
    })
}

/// The access flags that write an image.
const WRITE_ACCESS: vk::AccessFlags = vk::AccessFlags::from_raw(
    vk::AccessFlags::SHADER_WRITE.as_raw()
        | vk::AccessFlags::COLOR_ATTACHMENT_WRITE.as_raw()
        | vk::AccessFlags::DEPTH_STENCIL_ATTACHMENT_WRITE.as_raw()
        | vk::AccessFlags::TRANSFER_WRITE.as_raw()
        | vk::AccessFlags::HOST_WRITE.as_raw()
        | vk::AccessFlags::MEMORY_WRITE.as_raw(),
);

/// `AccessTexture` and its kin: the image a lookup finds in the callback's scope, after the
/// barrier into `layout` a `PipelineBarrier` access records, described as the Editor describes
/// it (the layout field left 0, the memory empty). False without a scope or the image.
fn access_image(
    find: impl FnOnce(&Scope) -> Option<ImageEntry>,
    sub: *const vk::ImageSubresource,
    layout: vk::ImageLayout,
    stages: vk::PipelineStageFlags,
    access_flags: vk::AccessFlags,
    mode: i32,
    out: *mut UnityVulkanImage,
) -> bool {
    // SAFETY: the plugin passes where to write (or null).
    let Some(out) = (unsafe { out.as_mut() }) else {
        return false;
    };
    // SAFETY: the plugin's subresource (or null for the whole image).
    let sub = unsafe { sub.as_ref() };
    with_state(|s| {
        let Some(scope) = s.scope.as_mut() else {
            return false;
        };
        let Some(entry) = find(scope) else {
            return false;
        };
        if !scope.accessed_textures.contains(&entry.texture) {
            scope.accessed_textures.push(entry.texture);
        }
        if access_flags.intersects(WRITE_ACCESS) && !scope.written_textures.contains(&entry.texture)
        {
            scope.written_textures.push(entry.texture);
        }
        match mode {
            ACCESS_OBSERVE_ONLY => {}
            ACCESS_PIPELINE_BARRIER => {
                if !scope.barrier_image(entry, sub, layout, stages, access_flags) {
                    return false;
                }
            }
            _ => {
                s.warn("AccessTexture with kUnityVulkanResourceAccess_Recreate");
                return false;
            }
        }
        *out = UnityVulkanImage {
            image: entry.image,
            aspect: entry.aspect,
            usage: entry.usage,
            format: entry.format,
            extent: entry.extent,
            tiling: vk::ImageTiling::OPTIMAL,
            image_type: entry.image_type,
            samples: entry.samples,
            layers: entry.layers,
            mip_count: entry.mips,
            ..Default::default()
        };
        true
    })
}

unsafe extern "C" fn access_texture(
    texture: *mut c_void,
    sub: *const vk::ImageSubresource,
    layout: vk::ImageLayout,
    stages: vk::PipelineStageFlags,
    access_flags: vk::AccessFlags,
    mode: i32,
    out: *mut UnityVulkanImage,
) -> bool {
    access_image(
        |s| s.by_pointer.get(&(texture as usize)).copied(),
        sub,
        layout,
        stages,
        access_flags,
        mode,
        out,
    )
}

unsafe extern "C" fn access_texture_by_id(
    id: u32,
    sub: *const vk::ImageSubresource,
    layout: vk::ImageLayout,
    stages: vk::PipelineStageFlags,
    access_flags: vk::AccessFlags,
    mode: i32,
    out: *mut UnityVulkanImage,
) -> bool {
    access_image(
        |s| s.by_handle.get(&(id as u64)).map(|t| t.color()),
        sub,
        layout,
        stages,
        access_flags,
        mode,
        out,
    )
}

/// A render buffer's image: its depth buffer, else its color (multisampled where the texture
/// is), or that color's resolve texture (`resolve`; multisampled textures only).
fn render_buffer_image(scope: &Scope, pointer: *mut c_void, resolve: bool) -> Option<ImageEntry> {
    let (handle, depth) = super::plugins::render_buffer(pointer as u64);
    let images = scope.by_handle.get(&handle)?;
    images.render_buffer(depth, resolve)
}

impl TextureImages {
    /// The color image a native texture pointer and a texture ID name: a bindTextureMS
    /// target's samples, else the texture (Unity 6000.0.71f1 Vulkan Editor,
    /// tests/projects/nativegfx `byId.*`: a custom blit's source ID gives the image
    /// GetNativeTexturePtr gives).
    fn color(self) -> ImageEntry {
        if self.bind_ms {
            self.msaa.unwrap_or(self.texture)
        } else {
            self.texture
        }
    }

    fn render_buffer(self, depth: bool, resolve: bool) -> Option<ImageEntry> {
        match (depth, resolve) {
            (true, false) => self.depth,
            (true, true) => None,
            (false, false) => Some(self.msaa.unwrap_or(self.texture)),
            // A bindTextureMS target exposes the samples through both accessors.
            // Without it, resolve access names the separate single-sample image.
            (false, true) => self
                .msaa
                .map(|samples| if self.bind_ms { samples } else { self.texture }),
        }
    }
}

unsafe extern "C" fn access_render_buffer_texture(
    buffer: *mut c_void,
    sub: *const vk::ImageSubresource,
    layout: vk::ImageLayout,
    stages: vk::PipelineStageFlags,
    access_flags: vk::AccessFlags,
    mode: i32,
    out: *mut UnityVulkanImage,
) -> bool {
    access_image(
        |s| render_buffer_image(s, buffer, false),
        sub,
        layout,
        stages,
        access_flags,
        mode,
        out,
    )
}

unsafe extern "C" fn access_render_buffer_resolve_texture(
    buffer: *mut c_void,
    sub: *const vk::ImageSubresource,
    layout: vk::ImageLayout,
    stages: vk::PipelineStageFlags,
    access_flags: vk::AccessFlags,
    mode: i32,
    out: *mut UnityVulkanImage,
) -> bool {
    access_image(
        |s| render_buffer_image(s, buffer, true),
        sub,
        layout,
        stages,
        access_flags,
        mode,
        out,
    )
}

unsafe extern "C" fn access_buffer(
    buffer: *mut c_void,
    stages: vk::PipelineStageFlags,
    access_flags: vk::AccessFlags,
    mode: i32,
    out: *mut UnityVulkanBuffer,
) -> bool {
    // SAFETY: the plugin passes where to write (or null).
    let Some(out) = (unsafe { out.as_mut() }) else {
        return false;
    };
    let handle = buffer as u64;
    with_state(|s| {
        let Some(scope) = s.scope.as_mut() else {
            return false;
        };
        let Some(&(raw, size, usage)) = scope.buffers.get(&handle) else {
            return false;
        };
        match mode {
            ACCESS_OBSERVE_ONLY => {}
            ACCESS_PIPELINE_BARRIER => {
                let barrier = vk::MemoryBarrier::default()
                    .src_access_mask(vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE)
                    .dst_access_mask(access_flags);
                let recorded = scope.outside(|scope, commands| {
                    // SAFETY: a command buffer in the recording state outside a render pass.
                    unsafe {
                        scope.device.cmd_pipeline_barrier(
                            commands,
                            vk::PipelineStageFlags::ALL_COMMANDS,
                            stages | vk::PipelineStageFlags::TOP_OF_PIPE,
                            vk::DependencyFlags::empty(),
                            &[barrier],
                            &[],
                            &[],
                        )
                    }
                });
                if recorded.is_none() {
                    return false;
                }
            }
            _ => {
                s.warn("AccessBuffer with kUnityVulkanResourceAccess_Recreate");
                return false;
            }
        }
        if !scope.accessed_buffers.contains(&handle) {
            scope.accessed_buffers.push(handle);
        }
        *out = UnityVulkanBuffer {
            buffer: raw,
            size_in_bytes: size as usize,
            usage,
            ..Default::default()
        };
        true
    })
}

unsafe extern "C" fn ensure_outside_render_pass() {
    with_state(|s| {
        if let Some(scope) = s.scope.as_mut() {
            scope.enter(false);
        }
    });
}

unsafe extern "C" fn ensure_inside_render_pass() {
    with_state(|s| {
        if let Some(scope) = s.scope.as_mut()
            && !scope.enter(true)
        {
            s.warn("EnsureInsideRenderPass without a render texture target (a single color, not the screen)");
        }
    });
}

unsafe extern "C" fn access_queue(_: QueueCallback, _: i32, _: *mut c_void, _: bool) {
    unsupported("AccessQueue (the callback is not called)");
}

unsafe extern "C" fn configure_swapchain(_: *const c_void) -> bool {
    unsupported("ConfigureSwapchain");
    false
}

/// The renderer's side: what plugins get from the device, made once.
pub(super) struct VulkanPlugins {
    device: ash::Device,
    pool: vk::CommandPool,
    pipeline_cache: vk::PipelineCache,
    /// Native texture pointers: the image of each (handle, depth buffer) lives here.
    slots: HashMap<(u64, bool), Arc<vk::Image>>,
    external: std::collections::HashSet<u64>,
    /// Plugin render passes, kept for the renderer's lifetime: a plugin may keep pipelines made
    /// for one, as Unity's own render passes stay.
    passes: HashMap<PassKey, vk::RenderPass>,
    /// Framebuffers over render texture targets, by the target's (color, depth) handles.
    framebuffers: HashMap<(u64, u64), CachedFramebuffer>,
    depth_resolves: HashMap<u64, (PluginPass, CachedFramebuffer, wgpu::NativeVulkanDepthPass)>,
    depth_resolve_supported: bool,
    /// What callbacks submitted (and framebuffers replaced), freed once the GPU finished their
    /// frame.
    retired: Vec<Retired>,
}

/// What identifies a plugin render pass: its attachments' formats and samples.
#[derive(Clone, Copy, PartialEq, Eq, Hash)]
struct PassKey {
    color: vk::Format,
    samples: vk::SampleCountFlags,
    depth: Option<vk::Format>,
    resolve: bool,
    depth_resolve: bool,
}

/// A framebuffer over a target's views, which it holds (their handles cannot be reused while it
/// lives), and the last frame that used it.
struct CachedFramebuffer {
    framebuffer: vk::Framebuffer,
    raw: Vec<vk::ImageView>,
    extent: vk::Extent2D,
    _views: Vec<wgpu::TextureView>,
    last_used: u64,
}

/// Command buffers, framebuffers and buffers in use by the GPU until `frame` is finished.
struct Retired {
    frame: u64,
    commands: Vec<vk::CommandBuffer>,
    framebuffers: Vec<CachedFramebuffer>,
    _buffers: Vec<wgpu::Buffer>,
}

impl VulkanPlugins {
    /// The device's handles for plugins; None when the renderer does not draw with Vulkan.
    pub fn new(device: &wgpu::Device, queue: &wgpu::Queue) -> Option<Self> {
        // SAFETY: the hal objects are only read, while the wgpu objects live.
        let hal = unsafe { device.as_hal::<Vulkan>() }?;
        let raw = hal.raw_device().clone();
        let shared = hal.shared_instance();
        let queue_hal = unsafe { queue.as_hal::<Vulkan>() }?;
        let family = hal.queue_family_index();
        let pool = unsafe {
            raw.create_command_pool(
                &vk::CommandPoolCreateInfo::default()
                    .queue_family_index(family)
                    .flags(vk::CommandPoolCreateFlags::TRANSIENT),
                None,
            )
        }
        .ok()?;
        // Plugins build pipelines with it, as with the Editor's (which it serializes).
        let pipeline_cache =
            unsafe { raw.create_pipeline_cache(&vk::PipelineCacheCreateInfo::default(), None) }
                .unwrap_or_default();
        let entry = shared.entry();
        let instance = UnityVulkanInstance {
            pipeline_cache,
            instance: shared.raw_instance().handle(),
            physical_device: hal.raw_physical_device(),
            device: raw.handle(),
            graphics_queue: queue_hal.as_raw(),
            get_instance_proc_addr: Some(entry.static_fn().get_instance_proc_addr),
            queue_family_index: family,
            reserved: [0; 8],
        };
        let depth_resolve_supported = if shared.instance_api_version() >= vk::API_VERSION_1_2 {
            let mut resolve = vk::PhysicalDeviceDepthStencilResolveProperties::default();
            let mut properties = vk::PhysicalDeviceProperties2::default().push_next(&mut resolve);
            // SAFETY: the query chain is valid for this instance version and physical device.
            unsafe {
                shared
                    .raw_instance()
                    .get_physical_device_properties2(hal.raw_physical_device(), &mut properties)
            };
            properties.properties.api_version >= vk::API_VERSION_1_2
                && resolve
                    .supported_depth_resolve_modes
                    .contains(vk::ResolveModeFlags::SAMPLE_ZERO)
                && resolve
                    .supported_stencil_resolve_modes
                    .contains(vk::ResolveModeFlags::SAMPLE_ZERO)
        } else {
            false
        };
        with_state(|s| s.instance = instance);
        Some(Self {
            device: raw,
            pool,
            pipeline_cache,
            slots: HashMap::new(),
            external: std::collections::HashSet::new(),
            passes: HashMap::new(),
            framebuffers: HashMap::new(),
            depth_resolves: HashMap::new(),
            depth_resolve_supported,
            retired: Vec::new(),
        })
    }

    /// A released texture's native pointers stop naming an image, and framebuffers over it go
    /// once the GPU is done with them.
    pub(super) fn release_depth_resolve(&mut self, handle: u64) {
        if let Some((_, framebuffer, _)) = self.depth_resolves.remove(&handle) {
            self.retire_framebuffer(framebuffer);
        }
    }

    pub fn release(&mut self, handle: u64) {
        self.release_depth_resolve(handle);
        self.external.remove(&handle);
        self.slots.remove(&(handle, false));
        self.slots.remove(&(handle, true));
        let released: Vec<(u64, u64)> = self
            .framebuffers
            .keys()
            .filter(|(color, depth)| *color == handle || *depth == handle)
            .copied()
            .collect();
        for key in released {
            if let Some(framebuffer) = self.framebuffers.remove(&key) {
                self.retire_framebuffer(framebuffer);
            }
        }
    }

    fn retire_framebuffer(&mut self, framebuffer: CachedFramebuffer) {
        self.retired.push(Retired {
            frame: framebuffer.last_used,
            commands: Vec::new(),
            framebuffers: vec![framebuffer],
            _buffers: Vec::new(),
        });
    }

    /// The render pass and framebuffer over the target whose textures are `handles` (made once
    /// for each; a framebuffer is made again when the target's views change). None when Vulkan
    /// refuses them.
    fn plugin_pass(
        &mut self,
        target: &PassTarget,
        handles: (u64, u64),
        frame: u64,
    ) -> Option<PluginPass> {
        let key = PassKey {
            color: target.color_format,
            samples: target.samples,
            depth: target.depth.map(|(_, format)| format),
            resolve: target.resolve.is_some(),
            depth_resolve: target.depth_resolve.is_some(),
        };
        let render_pass = match self.passes.get(&key) {
            Some(&pass) => pass,
            None => {
                // SAFETY: a valid description on the renderer's device.
                let pass = unsafe { create_render_pass(&self.device, key) }?;
                self.passes.insert(key, pass);
                pass
            }
        };
        let raw = target.raw_views();
        let current = self
            .framebuffers
            .get(&handles)
            .is_some_and(|f| f.raw == raw && f.extent == target.extent);
        if !current {
            if let Some(stale) = self.framebuffers.remove(&handles) {
                self.retire_framebuffer(stale);
            }
            // SAFETY: the views live while the cache entry holds them.
            let framebuffer = unsafe {
                self.device.create_framebuffer(
                    &vk::FramebufferCreateInfo::default()
                        .render_pass(render_pass)
                        .attachments(&raw)
                        .width(target.extent.width)
                        .height(target.extent.height)
                        .layers(1),
                    None,
                )
            }
            .ok()?;
            self.framebuffers.insert(
                handles,
                CachedFramebuffer {
                    framebuffer,
                    raw,
                    extent: target.extent,
                    _views: target.views.clone(),
                    last_used: frame,
                },
            );
        }
        let cached = self.framebuffers.get_mut(&handles)?;
        cached.last_used = frame;
        Some(PluginPass {
            render_pass,
            framebuffer: cached.framebuffer,
            extent: target.extent,
        })
    }

    /// Prepares a reusable depth/stencil publication pass for one texture allocation.
    pub(super) fn prepare_depth_resolve(
        &mut self,
        adapter: &wgpu::Adapter,
        device: &wgpu::Device,
        handle: u64,
        source: &wgpu::TextureView,
        destination: &wgpu::TextureView,
        frame: u64,
    ) -> bool {
        if !self.depth_resolve_supported
            || !depth_resolve_compatible(source.texture(), destination.texture())
        {
            return false;
        }
        let Some(format) = vk_format(adapter, source.texture().format()) else {
            return false;
        };
        let key = PassKey {
            color: vk::Format::UNDEFINED,
            samples: vk::SampleCountFlags::from_raw(source.texture().sample_count()),
            depth: Some(format),
            resolve: true,
            depth_resolve: true,
        };
        let render_pass = match self.passes.get(&key) {
            Some(&pass) => pass,
            None => {
                let Some(pass) = (unsafe { create_depth_resolve_pass(&self.device, key) }) else {
                    return false;
                };
                self.passes.insert(key, pass);
                pass
            }
        };
        // SAFETY: only reading handles; the cached views keep the images alive.
        let raw = unsafe {
            [source, destination]
                .into_iter()
                .map(|view| view.as_hal::<Vulkan>().map(|raw| raw.raw_handle()))
                .collect::<Option<Vec<_>>>()
        };
        let Some(raw) = raw else { return false };
        let size = source.texture().size();
        let extent = vk::Extent2D {
            width: size.width,
            height: size.height,
        };
        let framebuffer = unsafe {
            self.device.create_framebuffer(
                &vk::FramebufferCreateInfo::default()
                    .render_pass(render_pass)
                    .attachments(&raw)
                    .width(extent.width)
                    .height(extent.height)
                    .layers(1),
                None,
            )
        };
        let Ok(framebuffer) = framebuffer else {
            return false;
        };
        if let Some((_, old, _)) = self.depth_resolves.remove(&handle) {
            self.retire_framebuffer(old);
        }
        // SAFETY: this cache owns the compatible pass/framebuffer and retains both views
        // until the GPU completion fence; initialization is established before first recording.
        use ash::vk::Handle;
        let Some(prepared) = (unsafe {
            device.prepare_native_vulkan_depth_pass(
                source,
                destination,
                render_pass.as_raw(),
                framebuffer.as_raw(),
                extent.width,
                extent.height,
            )
        }) else {
            unsafe { self.device.destroy_framebuffer(framebuffer, None) };
            return false;
        };
        self.depth_resolves.insert(
            handle,
            (
                PluginPass {
                    render_pass,
                    framebuffer,
                    extent,
                },
                CachedFramebuffer {
                    framebuffer,
                    raw,
                    extent,
                    _views: vec![source.clone(), destination.clone()],
                    last_used: frame,
                },
                prepared,
            ),
        );
        true
    }

    pub(super) fn depth_resolve(&mut self, handle: u64, frame: u64) -> Option<DepthStencilResolve> {
        let (_, cached, prepared) = self.depth_resolves.get_mut(&handle)?;
        cached.last_used = frame;
        Some(DepthStencilResolve {
            prepared: prepared.clone(),
        })
    }

    /// Frees what callbacks of frames the GPU finished used.
    pub fn free_retired(&mut self, completed: u64) {
        let device = &self.device;
        let pool = self.pool;
        self.retired.retain(|retired| {
            if retired.frame > completed {
                return true;
            }
            // SAFETY: the GPU finished the frame that last used them.
            unsafe {
                if !retired.commands.is_empty() {
                    device.free_command_buffers(pool, &retired.commands);
                }
                for framebuffer in &retired.framebuffers {
                    device.destroy_framebuffer(framebuffer.framebuffer, None);
                }
            }
            false
        });
    }

    fn retire(&mut self, frame: u64, finished: &Finished, buffers: Vec<wgpu::Buffer>) {
        self.retired.push(Retired {
            frame,
            commands: finished.segments.iter().map(|&(c, _)| c).collect(),
            framebuffers: Vec::new(),
            _buffers: buffers,
        });
    }
}

impl Drop for VulkanPlugins {
    fn drop(&mut self) {
        with_state(|s| s.instance = UnityVulkanInstance::default());
        // SAFETY: once the device is idle nothing uses them; command buffers go with the pool.
        unsafe {
            let _ = self.device.device_wait_idle();
            for retired in self.retired.drain(..) {
                for framebuffer in retired.framebuffers {
                    self.device
                        .destroy_framebuffer(framebuffer.framebuffer, None);
                }
            }
            for (_, framebuffer) in self.framebuffers.drain() {
                self.device
                    .destroy_framebuffer(framebuffer.framebuffer, None);
            }
            for (_, (_, framebuffer, _)) in self.depth_resolves.drain() {
                self.device
                    .destroy_framebuffer(framebuffer.framebuffer, None);
            }
            for (_, pass) in self.passes.drain() {
                self.device.destroy_render_pass(pass, None);
            }
            self.device.destroy_command_pool(self.pool, None);
            self.device
                .destroy_pipeline_cache(self.pipeline_cache, None);
        }
    }
}

/// The state a texture rests in during a callback, and the Vulkan layout wgpu-hal gives it.
fn resting(texture: &wgpu::Texture) -> (wgpu::TextureUses, vk::ImageLayout) {
    let format = texture.format();
    let usage = texture.usage();
    let uses = if usage.contains(wgpu::TextureUsages::RENDER_ATTACHMENT) {
        if format.is_depth_stencil_format() {
            wgpu::TextureUses::DEPTH_STENCIL_WRITE
        } else {
            wgpu::TextureUses::COLOR_TARGET
        }
    } else if usage.contains(wgpu::TextureUsages::TEXTURE_BINDING) {
        wgpu::TextureUses::RESOURCE
    } else {
        wgpu::TextureUses::COPY_DST
    };
    (
        uses,
        wgpu::hal::vulkan::conv::derive_image_layout(uses, format),
    )
}

/// What a plugin learns of a wgpu texture (its raw image and description; `format` is the one
/// the renderer uses it in, sRGB where it is viewed so), and the texture among the callback's
/// `candidates` (put in its resting layout if the plugin accesses it).
fn image_entry(
    adapter: &wgpu::Adapter,
    texture: &wgpu::Texture,
    format: wgpu::TextureFormat,
    candidates: &mut Vec<(wgpu::Texture, wgpu::TextureUses)>,
) -> Option<ImageEntry> {
    let depth = texture.format().is_depth_stencil_format();
    // SAFETY: the raw handle is only read, while the texture lives (the candidates hold it).
    let (image, flags) = unsafe {
        texture
            .as_hal::<Vulkan>()
            .map(|raw| (raw.raw_handle(), raw.raw_usage()))
    }?;
    let (uses, resting_layout) = resting(texture);
    candidates.push((texture.clone(), uses));
    let aspect = if !depth {
        vk::ImageAspectFlags::COLOR
    } else if texture.format().has_stencil_aspect() {
        vk::ImageAspectFlags::DEPTH | vk::ImageAspectFlags::STENCIL
    } else {
        vk::ImageAspectFlags::DEPTH
    };
    let size = texture.size();
    let volume = texture.dimension() == wgpu::TextureDimension::D3;
    Some(ImageEntry {
        image,
        resting: resting_layout,
        aspect,
        usage: flags,
        format: vk_format(adapter, format).unwrap_or(vk::Format::UNDEFINED),
        extent: vk::Extent3D {
            width: size.width,
            height: size.height,
            depth: if volume {
                size.depth_or_array_layers
            } else {
                1
            },
        },
        image_type: if volume {
            vk::ImageType::TYPE_3D
        } else {
            vk::ImageType::TYPE_2D
        },
        samples: vk::SampleCountFlags::from_raw(texture.sample_count()),
        layers: if volume {
            1
        } else {
            size.depth_or_array_layers as i32
        },
        mips: texture.mip_level_count() as i32,
        texture: candidates.len() - 1,
    })
}

// Selected-release TextureFormat values; physical storage is distinct from sampling semantics.
const TEXTURE_FORMAT_BGRA32: i32 = 14;
const TEXTURE_FORMAT_RGB9E5_FLOAT: i32 = 22;

/// The packet's sampling kind for matching foreign storage. Borrowing never expands channels,
/// decodes blocks or substitutes a fallback image; the descriptor keeps physical storage.
fn foreign_texture_format(format: i32, linear: bool) -> Option<i32> {
    use crate::protocol::texture_format as F;
    Some(match format {
        4 | TEXTURE_FORMAT_BGRA32 => {
            if linear {
                F::LINEAR_RGBA8
            } else {
                F::SRGB_RGBA8
            }
        } // RGBA32 and BGRA32; the descriptor preserves physical channel order.
        10 => {
            if linear {
                F::BC1_DATA
            } else {
                F::BC1_COLOR
            }
        } // DXT1.
        12 => {
            if linear {
                F::BC3_DATA
            } else {
                F::BC3_COLOR
            }
        } // DXT5.
        TEXTURE_FORMAT_RGB9E5_FLOAT => F::RGBA32_FLOAT, // Float sampling, packed physical storage.
        26 => F::BC4,                                   // BC4.
        27 => F::BC5,                                   // BC5.
        72 => F::RG16_UNORM,                            // RG32.
        74 => F::RGBA16_UNORM,                          // RGBA64.
        75 => F::R8_SNORM,
        76 => F::RG8_SNORM,
        78 => F::RGBA8_SNORM,
        79 => F::R16_SNORM,
        80 => F::RG16_SNORM,
        82 => F::RGBA16_SNORM,
        9 => F::R16_UNORM,     // R16.
        15 => F::R16_FLOAT,    // RHalf.
        16 => F::RG16_FLOAT,   // RGHalf.
        17 => F::RGBA_HALF,    // RGBAHalf.
        18 => F::R32_FLOAT,    // RFloat.
        19 => F::RG32_FLOAT,   // RGFloat.
        20 => F::RGBA32_FLOAT, // RGBAFloat.
        62 => F::RG8_UNORM,    // RG16.
        63 => F::R8_UNORM,     // R8.
        _ => return None,
    })
}

fn foreign_texture_storage_format(
    base: wgpu::TextureFormat,
    packet_format: i32,
    native_format: i32,
) -> wgpu::TextureFormat {
    use crate::protocol::texture_format as F;
    let physical = match native_format {
        TEXTURE_FORMAT_BGRA32 => wgpu::TextureFormat::Bgra8Unorm,
        TEXTURE_FORMAT_RGB9E5_FLOAT => wgpu::TextureFormat::Rgb9e5Ufloat,
        _ => base,
    };
    if packet_format == F::SRGB_RGBA8 || F::block_color(packet_format) {
        physical.add_srgb_suffix()
    } else {
        physical
    }
}

/// Borrowed images need views of their physical format without mutable-format permission.
/// The packet carries the shader sampling kind; the owner supplied the actual channel order,
/// packing and encoding. No alternate view formats or pixel conversions are introduced.
fn foreign_texture_descriptor<'a>(
    descriptor: &wgpu::TextureDescriptor<'a>,
    format: i32,
    native_format: i32,
) -> wgpu::TextureDescriptor<'a> {
    let mut imported = descriptor.clone();
    imported.format = foreign_texture_storage_format(descriptor.format, format, native_format);
    imported.view_formats = &[];
    imported
}

fn validate_foreign_physical_storage(
    format: wgpu::TextureFormat,
    features: wgpu::Features,
    available: wgpu::TextureFormatFeatures,
) -> Result<(), String> {
    let required = wgpu::TextureUsages::TEXTURE_BINDING
        | wgpu::TextureUsages::COPY_SRC
        | wgpu::TextureUsages::COPY_DST;
    if !features.contains(format.required_features())
        || !available.allowed_usages.contains(required)
    {
        return Err(format!(
            "the Vulkan device cannot borrow {format:?} with sampled and transfer access"
        ));
    }
    Ok(())
}

/// Borrowing cannot decode or expand storage when a device lacks an exact format.
fn validate_foreign_texture_storage(
    packet: &crate::protocol::owned::Texture,
    features: wgpu::Features,
    caps: &crate::resources::NormFormatCaps,
) -> Result<(), String> {
    use crate::resources::{block_format, can_upload_blocks, texture_storage};
    let storage = texture_storage(packet, 1, caps);
    if let Some(fallback) = storage.fallback {
        return Err(format!(
            "the Vulkan device cannot borrow this physical format: {fallback:?}"
        ));
    }
    if !features.contains(storage.format.required_features()) {
        return Err(format!(
            "the Vulkan device cannot borrow {:?} storage",
            storage.format
        ));
    }
    if block_format(packet.format).is_some() {
        if !can_upload_blocks(packet.format, packet.width, packet.height, features) {
            return Err(
                "borrowed block storage needs a supported format and block-aligned base dimensions"
                    .into(),
            );
        }
        if packet.dimension == 3
            && !features.contains(wgpu::Features::TEXTURE_COMPRESSION_BC_SLICED_3D)
        {
            return Err("the Vulkan device cannot borrow volume block storage".into());
        }
    }
    Ok(())
}

impl UnityRenderer {
    /// A texture's native pointer on the Vulkan device: the address of its `VkImage`, stable for
    /// the texture (`depth`: its depth buffer's). 0 for an unknown texture.
    pub(super) fn vulkan_native_texture(&mut self, handle: u64, depth: bool) -> u64 {
        // A texture without a depth buffer gives its color image for it.
        let depth = self.resources.textures.get(&handle).is_some_and(|t| {
            (depth || t.format == 5) && t.depth_texture.is_some() && !t.depth_pointer_is_color()
        });
        let image = self.resources.textures.get(&handle).and_then(|t| {
            let texture = if depth {
                t.native_depth
                    .as_ref()
                    .map(|r| r.view.texture())
                    .or(t.depth_texture.as_ref())?
            } else if t.bind_ms {
                t.msaa.as_ref().map_or(&t.texture, |m| m.0.texture())
            } else {
                &t.texture
            };
            // SAFETY: the raw handle is only read.
            unsafe { texture.as_hal::<Vulkan>().map(|raw| raw.raw_handle()) }
        });
        let (Some(image), Some(plugins)) = (image, self.gpu.vulkan_plugins.as_mut()) else {
            return 0;
        };
        let slot = plugins
            .slots
            .entry((handle, depth))
            .or_insert_with(|| Arc::new(image));
        if **slot != image {
            *slot = Arc::new(image);
        }
        Arc::as_ptr(slot) as u64
    }

    /// Imports an initialized GENERAL-layout image, or reuses renderer-owned storage.
    pub(super) fn external_texture_vulkan(
        &mut self,
        handle: u64,
        native: u64,
        info: &crate::protocol::ExternalTextureInfo,
    ) -> Result<(), String> {
        use super::plugins::descriptor;
        use crate::protocol::owned;
        if native == 0 {
            return Err("the external Vulkan image pointer is null".into());
        }
        let plugins = self
            .gpu
            .vulkan_plugins
            .as_ref()
            .ok_or("the renderer does not use Vulkan")?;
        // SAFETY: the caller supplies a valid address of its VkImage for this native API.
        let image = unsafe { *(native as *const vk::Image) };
        if image == vk::Image::null() {
            return Err("the external Vulkan image is null".into());
        }
        let source = plugins
            .slots
            .iter()
            .find(|(_, known)| ***known == image)
            .map(|(&(source, depth), slot)| {
                (
                    source,
                    depth,
                    slot.clone(),
                    plugins.external.contains(&source),
                )
            });
        if let Some((source, depth, slot, external)) = source {
            if depth {
                return Err("external depth images are not supported".into());
            }
            let shown = self
                .resources
                .textures
                .get(&source)
                .ok_or("the external image owner has been released")?;
            let mut packet = descriptor(shown);
            if packet.dimension != info.dimension || shown.bind_ms {
                return Err(
                    "the external image must have the matching dimension and a single sample"
                        .into(),
                );
            }
            let storage = shown.texture.clone();
            packet.render_target = false;
            packet.random_write = false;
            packet.auto_generate_mips = false;
            packet.defer_mips = false;
            packet.depth_bits = 0;
            packet.samples = 1;
            self.install_external_texture(handle, &packet, storage, true, false);
            let plugins = self.gpu.vulkan_plugins.as_mut().unwrap();
            plugins.slots.insert((handle, false), slot);
            if external {
                plugins.external.insert(handle);
            }
            return Ok(());
        }
        // The API supplies the image address, not a queryable image descriptor. The caller
        // must describe its physical storage and initialize every mip in GENERAL layout.
        let format = foreign_texture_format(info.format, info.linear != 0).ok_or_else(|| {
            format!("plugin-owned Vulkan external TextureFormat {} has no exact borrowed storage mapping; supported storage is RGBA32, BGRA32, RGB9e5Float, R/RG/RGBA normalized, half or float, DXT1, DXT5, BC4 and BC5 in GENERAL layout", info.format)
        })?;
        let packet = owned::Texture {
            width: info.width,
            height: info.height,
            layers: if info.dimension == 4 { 6 } else { info.depth },
            dimension: info.dimension,
            format,
            mip_count: info.mip_count,
            filter_mode: 1,
            wrap_u: 1,
            wrap_v: 1,
            wrap_w: 1,
            samples: 1,
            ..Default::default()
        };
        validate_foreign_texture_storage(
            &packet,
            self.gpu.device.features(),
            &crate::resources::norm_format_caps(),
        )?;
        let storage =
            crate::resources::texture_storage(&packet, 1, &crate::resources::norm_format_caps());
        let physical = foreign_texture_storage_format(storage.format, format, info.format);
        validate_foreign_physical_storage(
            physical,
            self.gpu.device.features(),
            self.gpu.adapter.get_texture_format_features(physical),
        )?;
        let device = self.gpu.device.clone();
        self.resources.generation += 1;
        let gpu = crate::resources::upload_texture_with(
            &device,
            &self.gpu.queue,
            None,
            &packet,
            self.resources.generation,
            &mut |desc| {
                let imported = foreign_texture_descriptor(desc, format, info.format);
                let desc = &imported;
                let hal_desc = wgpu::hal::TextureDescriptor {
                    label: None,
                    size: desc.size,
                    mip_level_count: desc.mip_level_count,
                    sample_count: 1,
                    dimension: desc.dimension,
                    format: desc.format,
                    usage: wgpu::TextureUses::RESOURCE
                        | wgpu::TextureUses::COPY_SRC
                        | wgpu::TextureUses::COPY_DST,
                    memory_flags: wgpu::hal::MemoryFlags::empty(),
                    view_formats: Vec::new(),
                };
                // SAFETY: the plugin owns matching storage and keeps it alive through the
                // wrapper's last GPU use. The callback and External memory never free it.
                unsafe {
                    let hal = device.as_hal::<Vulkan>().expect("Vulkan device checked");
                    let raw = hal.texture_from_raw(
                        image,
                        &hal_desc,
                        Some(Box::new(|| {})),
                        wgpu::hal::vulkan::TextureMemory::External,
                    );
                    device.create_texture_from_hal::<Vulkan>(
                        raw,
                        desc,
                        wgpu::TextureUses::RESOURCE | wgpu::TextureUses::COPY_SRC,
                    )
                }
            },
        );
        self.install_external_gpu(handle, &packet, gpu, false, false);
        let plugins = self.gpu.vulkan_plugins.as_mut().unwrap();
        plugins.slots.insert((handle, false), Arc::new(image));
        plugins.external.insert(handle);
        Ok(())
    }
}

impl VulkanPlugins {
    /// Whether `handle` is an imported external texture or was exposed to native plugins (and
    /// may therefore be aliased by another handle sharing the same underlying `wgpu::Texture`).
    pub(super) fn has_shared(&self, handle: u64) -> bool {
        self.external.contains(&handle)
            || self.slots.contains_key(&(handle, false))
            || self.slots.contains_key(&(handle, true))
    }
}

impl UnityRenderer {
    /// Returns borrowed storage to its import layout before the wrapper stops using it.
    pub(super) fn restore_external_vulkan(&mut self, handle: u64) {
        if !self
            .gpu
            .vulkan_plugins
            .as_ref()
            .is_some_and(|p| p.external.contains(&handle))
        {
            return;
        }
        let Some(texture) = self.resources.textures.get(&handle).map(|gpu| &gpu.texture) else {
            return;
        };
        let mut encoder = self
            .gpu
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                label: Some("unbound external image release"),
            });
        encoder.transition_resources(
            std::iter::empty(),
            std::iter::once(wgpu::TextureTransition {
                texture,
                selector: None,
                state: wgpu::TextureUses::RESOURCE | wgpu::TextureUses::COPY_SRC,
            }),
        );
        self.gpu.queue.submit(std::iter::once(encoder.finish()));
        if let Err(error) = self.gpu.device.poll(wgpu::PollType::wait_indefinitely()) {
            tracing::error!("waiting for an external image release failed: {error}");
        }
    }

    /// Runs a plugin callback on the Vulkan device (see the module's documentation).
    pub(super) fn run_plugin_vulkan(&mut self, call: &PluginCall, invoke: impl FnOnce()) {
        let id = match *call {
            PluginCall::Event { id, .. } | PluginCall::EventAndData { id, .. } => Some(id),
            _ => None,
        };
        let config = id
            .and_then(|id| with_state(|s| s.configs.get(&id).copied()))
            .unwrap_or_default();
        if config.graphics_queue_access != 0 {
            unsupported("an event configured for graphics queue access (it is skipped)");
            return;
        }
        let target = self.plugin_render_pass_target();
        // The frame being recorded (the renderer counts a frame when its rendering begins).
        let frame = self.frame.frame_number + 1;
        let handles = self.targets.target_handles;
        let Some(plugins) = self.gpu.vulkan_plugins.as_mut() else {
            invoke();
            return;
        };
        let completed = self
            .gpu
            .frames_completed
            .load(std::sync::atomic::Ordering::Acquire);
        plugins.free_retired(completed);
        let pass = target
            .as_ref()
            .and_then(|t| plugins.plugin_pass(t, handles, frame));
        // Inside a render pass when the event asks for one; a DontCare event stays where the
        // stream is: inside the current target's pass while it draws (a camera's events),
        // outside elsewhere (nativegfx `plugin.dontcare.*`).
        let inside = match config.render_pass_precondition {
            ENSURE_INSIDE => {
                if pass.is_none() {
                    unsupported(
                        "kUnityVulkanRenderPass_EnsureInside events without a render texture target (a single color, not the screen): they are skipped",
                    );
                    return;
                }
                true
            }
            DONT_CARE => {
                if self.gpu.plugin_pass_open && pass.is_none() {
                    unsupported(
                        "a render pass for DontCare events while the screen or several colors are drawn (they run outside one)",
                    );
                }
                self.gpu.plugin_pass_open && pass.is_some()
            }
            _ => false,
        };
        // What the plugin can reach: textures it has pointers of, render textures (render
        // buffer pointers, texture IDs). Those it accesses are put in resting layouts first.
        let color_space = self.targets.color_space;
        let mut candidates: Vec<(wgpu::Texture, wgpu::TextureUses)> = Vec::new();
        let mut by_pointer = HashMap::new();
        let mut by_handle = HashMap::new();
        for (&handle, gpu) in &self.resources.textures {
            let pointed = plugins.slots.contains_key(&(handle, false))
                || plugins.slots.contains_key(&(handle, true));
            if !pointed && !gpu.render_target {
                continue;
            }
            let format = gpu.target_format(color_space);
            let Some(texture) =
                image_entry(&self.gpu.adapter, &gpu.texture, format, &mut candidates)
            else {
                continue;
            };
            let msaa = gpu.msaa.as_ref().and_then(|(view, _)| {
                image_entry(&self.gpu.adapter, view.texture(), format, &mut candidates)
            });
            let depth = gpu
                .depth_texture
                .as_ref()
                .and_then(|d| image_entry(&self.gpu.adapter, d, d.format(), &mut candidates));
            let published_depth = gpu.native_depth.as_ref().and_then(|r| {
                let t = r.view.texture();
                image_entry(&self.gpu.adapter, t, t.format(), &mut candidates)
            });
            let images = TextureImages {
                texture,
                msaa,
                depth,
                bind_ms: gpu.bind_ms,
            };
            for (is_depth, entry) in [
                (false, Some(images.color())),
                (true, published_depth.or(depth)),
            ] {
                if let (Some(entry), Some(slot)) =
                    (entry, plugins.slots.get_mut(&(handle, is_depth)))
                {
                    if **slot != entry.image {
                        *slot = Arc::new(entry.image);
                    }
                    by_pointer.insert(Arc::as_ptr(slot) as usize, entry);
                }
            }
            by_handle.insert(handle, images);
        }
        let buffers = self
            .resources
            .buffers
            .iter()
            .filter_map(|(&handle, b)| {
                // SAFETY: the raw handle is only read.
                let raw = unsafe { b.buffer.as_hal::<Vulkan>() }
                    .map(|raw| unsafe { raw.raw_handle() })?;
                Some((
                    handle,
                    (raw, b.buffer.size(), buffer_usage(b.buffer.usage())),
                ))
            })
            .collect();
        let mut scope = Scope {
            device: plugins.device.clone(),
            pool: plugins.pool,
            pass,
            attachments: target
                .as_ref()
                .map(|t| t.images.clone())
                .unwrap_or_default(),
            segments: Vec::new(),
            frame,
            safe: completed,
            by_pointer,
            by_handle,
            buffers,
            layouts: HashMap::new(),
            accessed_buffers: Vec::new(),
            accessed_textures: Vec::new(),
            written_textures: Vec::new(),
        };
        if !scope.enter(inside) {
            tracing::error!("Unbound: no command buffer for a Vulkan plugin callback");
            return;
        }
        with_state(|s| s.scope = Some(scope));
        invoke();
        let Some(scope) = with_state(|s| s.scope.take()) else {
            return;
        };
        let finished = scope.finish();
        // The resting layouts (wgpu's encoding), then the plugin's commands (raw encoding: an
        // encoder cannot mix the two), submitted together in that order.
        let mut transitions: Vec<(wgpu::Texture, wgpu::TextureUses)> = finished
            .accessed_textures
            .iter()
            .map(|&i| candidates[i].clone())
            .collect();
        if finished.segments.iter().any(|&(_, inside)| inside)
            && let Some(target) = &target
        {
            transitions.extend(target.textures.iter().map(|t| (t.clone(), resting(t).0)));
        }
        let mut commands = Vec::with_capacity(2);
        if !transitions.is_empty() {
            let mut transition =
                self.gpu
                    .device
                    .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                        label: Some("unbound vulkan plugin layouts"),
                    });
            transition.transition_resources(
                std::iter::empty(),
                transitions
                    .iter()
                    .map(|(texture, state)| wgpu::TextureTransition {
                        texture,
                        selector: None,
                        state: *state,
                    }),
            );
            commands.push(transition.finish());
        }
        let mut encoder = self
            .gpu
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                label: Some("unbound vulkan plugin"),
            });
        let device = plugins.device.clone();
        // SAFETY: the raw primary command buffer is recorded only inside this closure, in the
        // encoder's recording state; the command buffers and pass it executes outlive the
        // submission (retired below, the pass cached).
        unsafe {
            encoder.as_hal_mut::<Vulkan, _, _>(|hal| {
                if let Some(hal) = hal {
                    execute(&device, hal.raw_handle(), &finished);
                }
            })
        };
        commands.push(encoder.finish());
        // A multisampled target's single-sample image the plugin reached is what its texture
        // samples from then on: published to the retained resolve shaders read
        // (tests/projects/nativegfx `byId.*.False.after`, Unity 6000.0.71f1 Vulkan Editor: a
        // custom blit's clear of it is what the texture samples).
        let mut published: Option<wgpu::CommandEncoder> = None;
        for &i in &finished.written_textures {
            let Some(copies) = self.resolve_msaa_source(&candidates[i].0, true) else {
                continue;
            };
            let encoder = published.get_or_insert_with(|| {
                self.gpu
                    .device
                    .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                        label: Some("unbound vulkan plugin publish"),
                    })
            });
            for copy in copies {
                copy.encode(encoder);
            }
        }
        commands.extend(published.map(|encoder| encoder.finish()));
        self.gpu.queue.submit(commands);
        let kept = finished
            .accessed_buffers
            .iter()
            .filter_map(|handle| self.resources.buffers.get(handle).map(|b| b.buffer.clone()))
            .collect();
        if let Some(plugins) = self.gpu.vulkan_plugins.as_mut() {
            plugins.retire(frame, &finished, kept);
        }
        // An event that ran inside a pass leaves it open for the next event; one that ran
        // outside it (configured so) leaves it ended: a DontCare event after it runs outside
        // (nativegfx `plugin.dontcare.camera.2`).
        self.gpu.plugin_pass_open = inside;
    }

    /// The current target's color (multisampled where it is) and its depth as a plugin render
    /// pass's attachments; None for a target Unbound cannot begin one on (several colors, the
    /// screen, a slice of a 3D texture, a format with no Vulkan equivalent).
    fn plugin_render_pass_target(&self) -> Option<PassTarget> {
        let target = self.state.target.as_ref()?;
        // (A screen camera's stand-in is a render texture stored as the screen is: a plugin pass
        // over it draws into its top-down rows as onto the screen.)
        if !target.extra.is_empty() || target.screen || target.depth_slice.is_some() {
            return None;
        }
        // SAFETY: raw handles only read, while the target's views live (the renderer's).
        let (color, color_format) = match (&target.color, target.format) {
            (Some(c), Some(f)) => (
                unsafe { c.as_hal::<Vulkan>().map(|v| v.raw_handle()) }?,
                vk_format(&self.gpu.adapter, f)?,
            ),
            _ => (vk::ImageView::null(), vk::Format::UNDEFINED),
        };
        // A multisampled color resolves into the target's texture at the pass's end, as the
        // renderer's own passes do.
        let resolve = match target.resolve.as_ref().filter(|_| target.samples > 1) {
            Some(r) => Some((unsafe { r.as_hal::<Vulkan>().map(|v| v.raw_handle()) }?, r)),
            None => None,
        };
        // The depth attachment where its samples are the color's.
        let depth = match target
            .depth
            .as_ref()
            .filter(|d| d.texture().sample_count() == target.samples)
        {
            Some(d) => Some((
                unsafe { d.as_hal::<Vulkan>().map(|v| v.raw_handle()) }?,
                vk_format(&self.gpu.adapter, d.texture().format())?,
                d,
            )),
            None => None,
        };
        if color_format == vk::Format::UNDEFINED && depth.is_none() {
            return None;
        }
        let depth_handle = if self.targets.target_handles.1 == 0 {
            self.targets.target_handles.0
        } else {
            self.targets.target_handles.1
        };
        let depth_resolve = self
            .gpu
            .vulkan_plugins
            .as_ref()
            .filter(|p| p.depth_resolves.contains_key(&depth_handle))
            .and_then(|_| self.resources.textures.get(&depth_handle))
            .filter(|gpu| {
                depth.is_some_and(|(_, _, view)| gpu.depth_texture.as_ref() == Some(view.texture()))
            })
            .and_then(|gpu| gpu.native_depth.as_ref())
            .and_then(|r| unsafe { r.view.as_hal::<Vulkan>().map(|v| (v.raw_handle(), &r.view)) });
        let views: Vec<&wgpu::TextureView> = target
            .color
            .as_ref()
            .into_iter()
            .chain(depth.map(|(_, _, d)| d))
            .chain(resolve.map(|(_, r)| r))
            .chain(depth_resolve.map(|(_, r)| r))
            .collect();
        Some(PassTarget {
            color,
            samples: vk::SampleCountFlags::from_raw(target.samples),
            color_format,
            depth: depth.map(|(raw, format, _)| (raw, format)),
            resolve: resolve.map(|(raw, _)| raw),
            depth_resolve: depth_resolve.map(|(raw, _)| raw),
            textures: views.iter().map(|v| v.texture().clone()).collect(),
            // SAFETY: raw handles only read.
            images: views
                .iter()
                .filter_map(|v| unsafe { v.texture().as_hal::<Vulkan>().map(|r| r.raw_handle()) })
                .collect(),
            views: views.into_iter().cloned().collect(),
            extent: vk::Extent2D {
                width: target.width,
                height: target.height,
            },
        })
    }
}

/// Records a callback's command buffers into the renderer's: the plugin pass begun around those
/// recorded inside it, every other one ordered after all earlier work, and all later work after
/// the last.
unsafe fn execute(device: &ash::Device, primary: vk::CommandBuffer, finished: &Finished) {
    let mut open = false;
    for &(commands, inside) in &finished.segments {
        unsafe {
            match (inside, open, finished.pass) {
                (true, false, Some(pass)) => {
                    begin_render_pass(device, primary, pass);
                    open = true;
                }
                (false, true, _) => {
                    device.cmd_end_render_pass(primary);
                    open = false;
                    full_barrier(device, primary);
                }
                (false, false, _) => full_barrier(device, primary),
                _ => {}
            }
            device.cmd_execute_commands(primary, &[commands]);
        }
    }
    unsafe {
        if open {
            device.cmd_end_render_pass(primary);
        }
        full_barrier(device, primary);
    }
}

/// A plugin render pass's attachments.
struct PassTarget {
    color: vk::ImageView,
    samples: vk::SampleCountFlags,
    color_format: vk::Format,
    depth: Option<(vk::ImageView, vk::Format)>,
    extent: vk::Extent2D,
    /// The single-sample view a multisampled color resolves into.
    resolve: Option<vk::ImageView>,
    depth_resolve: Option<vk::ImageView>,
    /// The attachments' textures (put in their resting layouts first), images, and views (held
    /// by the framebuffer made over them).
    textures: Vec<wgpu::Texture>,
    images: Vec<vk::Image>,
    views: Vec<wgpu::TextureView>,
}

impl PassTarget {
    /// The framebuffer's attachments: color, depth, resolve.
    fn raw_views(&self) -> Vec<vk::ImageView> {
        (self.color != vk::ImageView::null())
            .then_some(self.color)
            .into_iter()
            .chain(self.depth.map(|(view, _)| view))
            .chain(self.resolve)
            .chain(self.depth_resolve)
            .collect()
    }
}

/// Cached publication work. Its views outlive the submission; framebuffer retirement follows
/// the same completed-frame fence as plugin render passes.
#[derive(Clone)]
pub(super) struct DepthStencilResolve {
    prepared: wgpu::NativeVulkanDepthPass,
}

fn depth_resolve_compatible(source: &wgpu::Texture, destination: &wgpu::Texture) -> bool {
    source.sample_count() > 1
        && destination.sample_count() == 1
        && source.format() == destination.format()
        && source.format().has_stencil_aspect()
        && source.dimension() == wgpu::TextureDimension::D2
        && destination.dimension() == wgpu::TextureDimension::D2
        && source.depth_or_array_layers() == 1
        && destination.depth_or_array_layers() == 1
        && source.size() == destination.size()
        && source
            .usage()
            .contains(wgpu::TextureUsages::RENDER_ATTACHMENT)
        && destination
            .usage()
            .contains(wgpu::TextureUsages::RENDER_ATTACHMENT)
}

impl DepthStencilResolve {
    pub(super) fn encode(&self, encoder: &mut wgpu::CommandEncoder) {
        if !encoder.run_native_vulkan_depth_pass(&self.prepared) {
            tracing::error!("Unbound: Vulkan depth/stencil publication could not be recorded");
        }
    }
}

unsafe fn create_depth_resolve_pass(device: &ash::Device, key: PassKey) -> Option<vk::RenderPass> {
    let format = key.depth?;
    let has_color = key.color != vk::Format::UNDEFINED;
    let attachment = |format, samples, depth| {
        vk::AttachmentDescription2::default()
            .format(format)
            .samples(samples)
            .load_op(vk::AttachmentLoadOp::LOAD)
            .store_op(vk::AttachmentStoreOp::STORE)
            .stencil_load_op(vk::AttachmentLoadOp::LOAD)
            .stencil_store_op(vk::AttachmentStoreOp::STORE)
            .initial_layout(if depth {
                vk::ImageLayout::DEPTH_STENCIL_ATTACHMENT_OPTIMAL
            } else {
                vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL
            })
            .final_layout(if depth {
                vk::ImageLayout::DEPTH_STENCIL_ATTACHMENT_OPTIMAL
            } else {
                vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL
            })
    };
    let mut attachments = Vec::with_capacity(4);
    if has_color {
        attachments.push(attachment(key.color, key.samples, false));
    }
    let source = vk::AttachmentReference2::default()
        .attachment(attachments.len() as u32)
        .layout(vk::ImageLayout::DEPTH_STENCIL_ATTACHMENT_OPTIMAL);
    attachments.push(attachment(format, key.samples, true));
    let color = [vk::AttachmentReference2::default()
        .attachment(0)
        .layout(vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL)];
    let color_resolve = [vk::AttachmentReference2::default()
        .attachment(attachments.len() as u32)
        .layout(vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL)];
    if has_color && key.resolve {
        attachments.push(attachment(key.color, vk::SampleCountFlags::TYPE_1, false));
    }
    let destination = vk::AttachmentReference2::default()
        .attachment(attachments.len() as u32)
        .layout(vk::ImageLayout::DEPTH_STENCIL_ATTACHMENT_OPTIMAL);
    attachments.push(attachment(format, vk::SampleCountFlags::TYPE_1, true));
    let mut resolve = vk::SubpassDescriptionDepthStencilResolve::default()
        .depth_resolve_mode(vk::ResolveModeFlags::SAMPLE_ZERO)
        .stencil_resolve_mode(vk::ResolveModeFlags::SAMPLE_ZERO)
        .depth_stencil_resolve_attachment(&destination);
    let mut subpass = vk::SubpassDescription2::default()
        .pipeline_bind_point(vk::PipelineBindPoint::GRAPHICS)
        .depth_stencil_attachment(&source)
        .push_next(&mut resolve);
    if has_color {
        subpass = subpass.color_attachments(&color);
    }
    if has_color && key.resolve {
        subpass = subpass.resolve_attachments(&color_resolve);
    }
    let subpasses = [subpass];
    let dependencies = [(vk::SUBPASS_EXTERNAL, 0), (0, vk::SUBPASS_EXTERNAL)].map(|(src, dst)| {
        vk::SubpassDependency2::default()
            .src_subpass(src)
            .dst_subpass(dst)
            .src_stage_mask(vk::PipelineStageFlags::ALL_COMMANDS)
            .dst_stage_mask(vk::PipelineStageFlags::ALL_COMMANDS)
            .src_access_mask(vk::AccessFlags::MEMORY_WRITE)
            .dst_access_mask(vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE)
    });
    unsafe {
        device.create_render_pass2(
            &vk::RenderPassCreateInfo2::default()
                .attachments(&attachments)
                .subpasses(&subpasses)
                .dependencies(&dependencies),
            None,
        )
    }
    .ok()
}

/// A render pass over a target as `key` describes it (attachments loaded and stored, in their
/// resting layouts) whose contents are secondary command buffers.
/// Where a plugin render pass's attachments sit (without a depth resolve): its color (absent for
/// a depth-only target, whose color format is undefined), its depth, then the color's resolve.
#[derive(Debug, PartialEq, Eq)]
struct PassAttachments {
    color: Option<u32>,
    depth: Option<u32>,
    resolve: Option<u32>,
    count: u32,
}

impl PassAttachments {
    fn of(key: &PassKey) -> PassAttachments {
        let mut count = 0;
        let mut next = |present: bool| {
            present.then(|| {
                count += 1;
                count - 1
            })
        };
        let has_color = key.color != vk::Format::UNDEFINED;
        let color = next(has_color);
        let depth = next(key.depth.is_some());
        let resolve = next(has_color && key.resolve);
        PassAttachments {
            color,
            depth,
            resolve,
            count,
        }
    }
}

/// A render pass over a target as `key` describes it (attachments loaded and stored, in their
/// resting layouts) whose contents are secondary command buffers.
unsafe fn create_render_pass(device: &ash::Device, key: PassKey) -> Option<vk::RenderPass> {
    if key.depth_resolve {
        return unsafe { create_depth_resolve_pass(device, key) };
    }
    let at = PassAttachments::of(&key);
    let mut attachments = Vec::with_capacity(at.count as usize);
    if at.color.is_some() {
        attachments.push(
            vk::AttachmentDescription::default()
                .format(key.color)
                .samples(key.samples)
                .load_op(vk::AttachmentLoadOp::LOAD)
                .store_op(vk::AttachmentStoreOp::STORE)
                .stencil_load_op(vk::AttachmentLoadOp::DONT_CARE)
                .stencil_store_op(vk::AttachmentStoreOp::DONT_CARE)
                .initial_layout(vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL)
                .final_layout(vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL),
        );
    }
    if let Some(format) = key.depth {
        attachments.push(
            vk::AttachmentDescription::default()
                .format(format)
                .samples(key.samples)
                .load_op(vk::AttachmentLoadOp::LOAD)
                .store_op(vk::AttachmentStoreOp::STORE)
                .stencil_load_op(vk::AttachmentLoadOp::LOAD)
                .stencil_store_op(vk::AttachmentStoreOp::STORE)
                .initial_layout(vk::ImageLayout::DEPTH_STENCIL_ATTACHMENT_OPTIMAL)
                .final_layout(vk::ImageLayout::DEPTH_STENCIL_ATTACHMENT_OPTIMAL),
        );
    }
    if at.resolve.is_some() {
        attachments.push(
            vk::AttachmentDescription::default()
                .format(key.color)
                .samples(vk::SampleCountFlags::TYPE_1)
                .load_op(vk::AttachmentLoadOp::DONT_CARE)
                .store_op(vk::AttachmentStoreOp::STORE)
                .stencil_load_op(vk::AttachmentLoadOp::DONT_CARE)
                .stencil_store_op(vk::AttachmentStoreOp::DONT_CARE)
                .initial_layout(vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL)
                .final_layout(vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL),
        );
    }
    let color_ref = at.color.map(|attachment| {
        [vk::AttachmentReference {
            attachment,
            layout: vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL,
        }]
    });
    let depth_ref = at.depth.map(|attachment| vk::AttachmentReference {
        attachment,
        layout: vk::ImageLayout::DEPTH_STENCIL_ATTACHMENT_OPTIMAL,
    });
    let resolve_ref = at.resolve.map(|attachment| {
        [vk::AttachmentReference {
            attachment,
            layout: vk::ImageLayout::COLOR_ATTACHMENT_OPTIMAL,
        }]
    });
    let mut subpass =
        vk::SubpassDescription::default().pipeline_bind_point(vk::PipelineBindPoint::GRAPHICS);
    if let Some(color_ref) = &color_ref {
        subpass = subpass.color_attachments(color_ref);
    }
    if let Some(resolve_ref) = &resolve_ref {
        subpass = subpass.resolve_attachments(resolve_ref);
    }
    if let Some(depth_ref) = &depth_ref {
        subpass = subpass.depth_stencil_attachment(depth_ref);
    }
    // Everything before, then the pass; the pass, then everything after.
    let dependencies = [
        vk::SubpassDependency {
            src_subpass: vk::SUBPASS_EXTERNAL,
            dst_subpass: 0,
            src_stage_mask: vk::PipelineStageFlags::ALL_COMMANDS,
            dst_stage_mask: vk::PipelineStageFlags::ALL_COMMANDS,
            src_access_mask: vk::AccessFlags::MEMORY_WRITE,
            dst_access_mask: vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE,
            dependency_flags: vk::DependencyFlags::empty(),
        },
        vk::SubpassDependency {
            src_subpass: 0,
            dst_subpass: vk::SUBPASS_EXTERNAL,
            src_stage_mask: vk::PipelineStageFlags::ALL_COMMANDS,
            dst_stage_mask: vk::PipelineStageFlags::ALL_COMMANDS,
            src_access_mask: vk::AccessFlags::MEMORY_WRITE,
            dst_access_mask: vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE,
            dependency_flags: vk::DependencyFlags::empty(),
        },
    ];
    let subpasses = [subpass];
    unsafe {
        device.create_render_pass(
            &vk::RenderPassCreateInfo::default()
                .attachments(&attachments)
                .subpasses(&subpasses)
                .dependencies(&dependencies),
            None,
        )
    }
    .ok()
}

unsafe fn begin_render_pass(device: &ash::Device, primary: vk::CommandBuffer, pass: PluginPass) {
    unsafe {
        device.cmd_begin_render_pass(
            primary,
            &vk::RenderPassBeginInfo::default()
                .render_pass(pass.render_pass)
                .framebuffer(pass.framebuffer)
                .render_area(vk::Rect2D {
                    offset: vk::Offset2D::default(),
                    extent: pass.extent,
                }),
            vk::SubpassContents::SECONDARY_COMMAND_BUFFERS,
        )
    };
}

/// A secondary command buffer begun for recording, inside `pass` (with the viewport and scissor
/// set to its target, as Unity sets them) or outside any.
unsafe fn begin_secondary(
    device: &ash::Device,
    pool: vk::CommandPool,
    pass: Option<PluginPass>,
) -> Option<vk::CommandBuffer> {
    let commands = unsafe {
        device.allocate_command_buffers(
            &vk::CommandBufferAllocateInfo::default()
                .command_pool(pool)
                .level(vk::CommandBufferLevel::SECONDARY)
                .command_buffer_count(1),
        )
    }
    .ok()?[0];
    let inheritance = vk::CommandBufferInheritanceInfo::default()
        .render_pass(pass.map_or(vk::RenderPass::null(), |p| p.render_pass))
        .subpass(0)
        .framebuffer(pass.map_or(vk::Framebuffer::null(), |p| p.framebuffer));
    let flags = if pass.is_some() {
        vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT
            | vk::CommandBufferUsageFlags::RENDER_PASS_CONTINUE
    } else {
        vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT
    };
    let begun = unsafe {
        device.begin_command_buffer(
            commands,
            &vk::CommandBufferBeginInfo::default()
                .flags(flags)
                .inheritance_info(&inheritance),
        )
    };
    if begun.is_err() {
        unsafe { device.free_command_buffers(pool, &[commands]) };
        return None;
    }
    if let Some(pass) = pass {
        unsafe {
            device.cmd_set_viewport(
                commands,
                0,
                &[vk::Viewport {
                    x: 0.0,
                    y: 0.0,
                    width: pass.extent.width as f32,
                    height: pass.extent.height as f32,
                    min_depth: 0.0,
                    max_depth: 1.0,
                }],
            );
            device.cmd_set_scissor(
                commands,
                0,
                &[vk::Rect2D {
                    offset: vk::Offset2D::default(),
                    extent: pass.extent,
                }],
            );
        }
    }
    Some(commands)
}

/// Orders all earlier commands' memory before all later commands.
unsafe fn full_barrier(device: &ash::Device, commands: vk::CommandBuffer) {
    let barrier = vk::MemoryBarrier::default()
        .src_access_mask(vk::AccessFlags::MEMORY_WRITE)
        .dst_access_mask(vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE);
    unsafe {
        device.cmd_pipeline_barrier(
            commands,
            vk::PipelineStageFlags::ALL_COMMANDS,
            vk::PipelineStageFlags::ALL_COMMANDS,
            vk::DependencyFlags::empty(),
            &[barrier],
            &[],
            &[],
        )
    };
}

fn buffer_usage(usage: wgpu::BufferUsages) -> vk::BufferUsageFlags {
    let mut flags = vk::BufferUsageFlags::empty();
    for (wgpu_usage, vk_usage) in [
        (
            wgpu::BufferUsages::COPY_SRC,
            vk::BufferUsageFlags::TRANSFER_SRC,
        ),
        (
            wgpu::BufferUsages::COPY_DST,
            vk::BufferUsageFlags::TRANSFER_DST,
        ),
        (
            wgpu::BufferUsages::UNIFORM,
            vk::BufferUsageFlags::UNIFORM_BUFFER,
        ),
        (
            wgpu::BufferUsages::STORAGE,
            vk::BufferUsageFlags::STORAGE_BUFFER,
        ),
        (
            wgpu::BufferUsages::INDEX,
            vk::BufferUsageFlags::INDEX_BUFFER,
        ),
        (
            wgpu::BufferUsages::VERTEX,
            vk::BufferUsageFlags::VERTEX_BUFFER,
        ),
        (
            wgpu::BufferUsages::INDIRECT,
            vk::BufferUsageFlags::INDIRECT_BUFFER,
        ),
    ] {
        if usage.contains(wgpu_usage) {
            flags |= vk_usage;
        }
    }
    flags
}

/// The Vulkan format wgpu-hal stores a wgpu format in on this device (None: not Vulkan, or a
/// format it has none for).
pub fn vk_format(adapter: &wgpu::Adapter, format: wgpu::TextureFormat) -> Option<vk::Format> {
    // SAFETY: the hal adapter is only read, while the wgpu adapter lives.
    let hal = unsafe { adapter.as_hal::<Vulkan>() }?;
    Some(hal.texture_format_as_raw(format)).filter(|f| *f != vk::Format::UNDEFINED)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A plugin pass over a depth-only target (no color format) has its depth alone, at
    /// attachment 0, and no color or resolve; with a color, the depth follows it.
    #[test]
    fn a_depth_only_plugin_pass_has_its_depth_alone() {
        let key = |color, depth, resolve| PassKey {
            color,
            samples: vk::SampleCountFlags::TYPE_1,
            depth,
            resolve,
            depth_resolve: false,
        };
        let d32 = Some(vk::Format::D32_SFLOAT);
        let depth_only = PassAttachments::of(&key(vk::Format::UNDEFINED, d32, false));
        assert_eq!(
            depth_only,
            PassAttachments {
                color: None,
                depth: Some(0),
                resolve: None,
                count: 1
            }
        );
        // A resolve needs a color.
        assert_eq!(
            PassAttachments::of(&key(vk::Format::UNDEFINED, d32, true)),
            depth_only
        );
        assert_eq!(
            PassAttachments::of(&key(vk::Format::R8G8B8A8_UNORM, d32, true)),
            PassAttachments {
                color: Some(0),
                depth: Some(1),
                resolve: Some(2),
                count: 3
            }
        );
        assert_eq!(
            PassAttachments::of(&key(vk::Format::R8G8B8A8_UNORM, None, true)),
            PassAttachments {
                color: Some(0),
                depth: None,
                resolve: Some(1),
                count: 2
            }
        );
    }

    #[test]
    fn foreign_srgb_views_need_no_mutable_format_permission() {
        use crate::protocol::texture_format as F;
        let original = wgpu::TextureDescriptor {
            label: None,
            size: wgpu::Extent3d {
                width: 8,
                height: 4,
                depth_or_array_layers: 1,
            },
            mip_level_count: 4,
            sample_count: 1,
            dimension: wgpu::TextureDimension::D2,
            format: wgpu::TextureFormat::Rgba8Unorm,
            usage: wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::COPY_SRC,
            view_formats: &[wgpu::TextureFormat::Rgba8UnormSrgb],
        };
        let srgb = foreign_texture_descriptor(&original, F::SRGB_RGBA8, 4);
        assert_eq!(srgb.format, wgpu::TextureFormat::Rgba8UnormSrgb);
        assert!(srgb.view_formats.is_empty());
        assert_eq!(srgb.mip_level_count, 4);
        assert_eq!(srgb.size, original.size);
        for (code, native, base, srgb) in [
            (
                F::BC1_COLOR,
                10,
                wgpu::TextureFormat::Bc1RgbaUnorm,
                wgpu::TextureFormat::Bc1RgbaUnormSrgb,
            ),
            (
                F::BC3_COLOR,
                12,
                wgpu::TextureFormat::Bc3RgbaUnorm,
                wgpu::TextureFormat::Bc3RgbaUnormSrgb,
            ),
        ] {
            let descriptor = wgpu::TextureDescriptor {
                format: base,
                ..original.clone()
            };
            let imported = foreign_texture_descriptor(&descriptor, code, native);
            assert_eq!(imported.format, srgb);
            assert!(imported.view_formats.is_empty());
            assert_eq!(imported.size, descriptor.size);
            assert_eq!(imported.mip_level_count, descriptor.mip_level_count);
            assert_eq!(descriptor.format, base);
        }
        let linear = foreign_texture_descriptor(&original, F::LINEAR_RGBA8, 4);
        assert_eq!(linear.format, wgpu::TextureFormat::Rgba8Unorm);
        assert!(linear.view_formats.is_empty());
        assert_eq!(original.format, wgpu::TextureFormat::Rgba8Unorm);
        assert_eq!(
            original.view_formats,
            &[wgpu::TextureFormat::Rgba8UnormSrgb]
        );
    }

    #[test]
    fn borrowed_channel_order_and_packing_keep_exact_views() {
        use crate::protocol::texture_format as F;
        for (native, code, base, expected) in [
            (
                14,
                F::LINEAR_RGBA8,
                wgpu::TextureFormat::Rgba8Unorm,
                wgpu::TextureFormat::Bgra8Unorm,
            ),
            (
                14,
                F::SRGB_RGBA8,
                wgpu::TextureFormat::Rgba8Unorm,
                wgpu::TextureFormat::Bgra8UnormSrgb,
            ),
            (
                22,
                F::RGBA32_FLOAT,
                wgpu::TextureFormat::Rgba32Float,
                wgpu::TextureFormat::Rgb9e5Ufloat,
            ),
        ] {
            let original = wgpu::TextureDescriptor {
                label: None,
                size: wgpu::Extent3d {
                    width: 7,
                    height: 3,
                    depth_or_array_layers: 1,
                },
                mip_level_count: 3,
                sample_count: 1,
                dimension: wgpu::TextureDimension::D2,
                format: base,
                usage: wgpu::TextureUsages::TEXTURE_BINDING
                    | wgpu::TextureUsages::COPY_SRC
                    | wgpu::TextureUsages::COPY_DST,
                view_formats: &[wgpu::TextureFormat::Rgba8UnormSrgb],
            };
            let imported = foreign_texture_descriptor(&original, code, native);
            assert_eq!(imported.format, expected);
            assert_eq!(imported.size, original.size);
            assert_eq!(imported.usage, original.usage);
            assert_eq!(imported.mip_level_count, original.mip_level_count);
            assert!(imported.view_formats.is_empty());
            assert_eq!(original.format, base);
            let available = wgpu::TextureFormatFeatures {
                allowed_usages: original.usage,
                flags: wgpu::TextureFormatFeatureFlags::empty(),
            };
            assert!(
                validate_foreign_physical_storage(expected, wgpu::Features::empty(), available)
                    .is_ok()
            );
            assert!(
                validate_foreign_physical_storage(
                    expected,
                    wgpu::Features::empty(),
                    wgpu::TextureFormatFeatures {
                        allowed_usages: original.usage - wgpu::TextureUsages::COPY_DST,
                        ..available
                    }
                )
                .is_err()
            );
        }
    }

    #[test]
    fn foreign_storage_rejects_conversion_and_missing_block_support() {
        use crate::protocol::{owned, texture_format as F};
        use crate::resources::NormFormatCaps;
        let packet = |format| owned::Texture {
            format,
            width: 8,
            height: 4,
            dimension: 2,
            mip_count: 4,
            ..Default::default()
        };
        let none = NormFormatCaps::NONE;
        let features = wgpu::Features::empty();
        for code in [F::LINEAR_RGBA8, F::RGBA_HALF, F::R32_FLOAT] {
            assert!(validate_foreign_texture_storage(&packet(code), features, &none).is_ok());
        }
        for code in [
            F::R16_UNORM,
            F::RG16_UNORM,
            F::RGBA16_UNORM,
            F::R8_SNORM,
            F::RG16_SNORM,
        ] {
            assert!(validate_foreign_texture_storage(&packet(code), features, &none).is_err());
        }
        let full = Some(wgpu::TextureFormatFeatures {
            allowed_usages: wgpu::TextureUsages::all(),
            flags: wgpu::TextureFormatFeatureFlags::all(),
        });
        let caps = NormFormatCaps { rg16: full, ..none };
        // Format availability alone does not enable the device feature.
        assert!(validate_foreign_texture_storage(&packet(F::RG16_UNORM), features, &caps).is_err());
        assert!(
            validate_foreign_texture_storage(
                &packet(F::RG16_UNORM),
                wgpu::Features::TEXTURE_FORMAT_16BIT_NORM,
                &caps
            )
            .is_ok()
        );
        let bc = wgpu::Features::TEXTURE_COMPRESSION_BC;
        for code in [
            F::BC1_DATA,
            F::BC1_COLOR,
            F::BC3_DATA,
            F::BC3_COLOR,
            F::BC4,
            F::BC5,
        ] {
            let mut texture = packet(code);
            assert!(validate_foreign_texture_storage(&texture, features, &none).is_err());
            assert!(validate_foreign_texture_storage(&texture, bc, &none).is_ok());
            texture.width = 7;
            assert!(validate_foreign_texture_storage(&texture, bc, &none).is_err());
            texture.width = 8;
            texture.dimension = 3;
            assert!(validate_foreign_texture_storage(&texture, bc, &none).is_err());
            assert!(
                validate_foreign_texture_storage(
                    &texture,
                    bc | wgpu::Features::TEXTURE_COMPRESSION_BC_SLICED_3D,
                    &none
                )
                .is_ok()
            );
        }
    }

    #[test]
    fn foreign_formats_preserve_channels_precision_and_color_space() {
        use crate::protocol::texture_format as F;
        let cases = [
            (4, F::LINEAR_RGBA8),
            (14, F::LINEAR_RGBA8),
            (22, F::RGBA32_FLOAT),
            (9, F::R16_UNORM),
            (15, F::R16_FLOAT),
            (16, F::RG16_FLOAT),
            (17, F::RGBA_HALF),
            (18, F::R32_FLOAT),
            (19, F::RG32_FLOAT),
            (20, F::RGBA32_FLOAT),
            (62, F::RG8_UNORM),
            (63, F::R8_UNORM),
            (10, F::BC1_DATA),
            (12, F::BC3_DATA),
            (26, F::BC4),
            (27, F::BC5),
            (72, F::RG16_UNORM),
            (74, F::RGBA16_UNORM),
            (75, F::R8_SNORM),
            (76, F::RG8_SNORM),
            (78, F::RGBA8_SNORM),
            (79, F::R16_SNORM),
            (80, F::RG16_SNORM),
            (82, F::RGBA16_SNORM),
        ];
        for (input, expected) in cases {
            assert_eq!(foreign_texture_format(input, true), Some(expected));
            assert_eq!(
                foreign_texture_format(input, false),
                Some(match input {
                    4 | 14 => F::SRGB_RGBA8,
                    10 => F::BC1_COLOR,
                    12 => F::BC3_COLOR,
                    _ => expected,
                })
            );
        }
        // These need channel conversion, a distinct channel order, packed storage or other blocks.
        for unsupported in [-1, 0, 1, 3, 5, 7, 24, 25, i32::MAX] {
            assert_eq!(foreign_texture_format(unsupported, true), None);
        }
    }

    /// On a device that is not Vulkan the interfaces answer no to what needs no device, and
    /// give nothing where the Editor would end.
    #[test]
    fn the_interfaces_elsewhere_refuse_without_a_device() {
        let v2 = &elsewhere::V2;
        unsafe {
            assert!(!(v2.v1.intercept_initialization)(
                None,
                std::ptr::null_mut()
            ));
            assert!(!(v2.add_intercept_initialization)(
                None,
                std::ptr::null_mut(),
                0
            ));
            assert!(!(v2.remove_intercept_initialization)(None));
            assert!((v2.v1.intercept_vulkan_api)(c"vkCreateImage".as_ptr(), None).is_none());
            assert!(!(v2.v1.configure_swapchain)(std::ptr::null()));
            let instance = (v2.v1.instance)();
            assert_eq!(instance.instance, vk::Instance::null());
            assert!(!(v2.v1.command_recording_state)(std::ptr::null_mut(), 0));
        }
    }
    use std::mem::{offset_of, size_of};
    use unbound_plugin_api::vulkan::UnityVulkanMemory;

    /// The structs are laid out as IUnityGraphicsVulkan.h's on LP64 (x86-64, arm64).
    #[test]
    fn structs_have_the_headers_layout() {
        assert_eq!(size_of::<UnityVulkanInstance>(), 120);
        assert_eq!(offset_of!(UnityVulkanInstance, queue_family_index), 48);
        assert_eq!(size_of::<UnityVulkanMemory>(), 72);
        assert_eq!(size_of::<UnityVulkanImage>(), 160);
        assert_eq!(offset_of!(UnityVulkanImage, image), 72);
        assert_eq!(offset_of!(UnityVulkanImage, layout), 80);
        assert_eq!(offset_of!(UnityVulkanImage, mip_count), 124);
        assert_eq!(size_of::<UnityVulkanBuffer>(), 128);
        assert_eq!(offset_of!(UnityVulkanBuffer, usage), 88);
        assert_eq!(size_of::<UnityVulkanRecordingState>(), 88);
        assert_eq!(offset_of!(UnityVulkanRecordingState, sub_pass_index), 32);
        assert_eq!(offset_of!(UnityVulkanRecordingState, safe_frame_number), 48);
        assert_eq!(size_of::<EventConfig>(), 12);
        assert_eq!(size_of::<IUnityGraphicsVulkan>(), 14 * size_of::<usize>());
        assert_eq!(
            offset_of!(IUnityGraphicsVulkanV2, add_intercept_initialization),
            14 * size_of::<usize>()
        );
    }

    #[test]
    fn render_buffer_resolve_access_tracks_storage_and_bind_mode() {
        use ash::vk::Handle;
        let image = |id| ImageEntry {
            image: vk::Image::from_raw(id),
            resting: vk::ImageLayout::GENERAL,
            aspect: vk::ImageAspectFlags::COLOR,
            usage: vk::ImageUsageFlags::SAMPLED,
            format: vk::Format::R8G8B8A8_UNORM,
            extent: vk::Extent3D {
                width: 7,
                height: 3,
                depth: 1,
            },
            image_type: vk::ImageType::TYPE_2D,
            samples: vk::SampleCountFlags::TYPE_1,
            layers: 1,
            mips: 1,
            texture: 0,
        };
        for bind_ms in [false, true] {
            for multisampled in [false, true] {
                let images = TextureImages {
                    texture: image(1),
                    msaa: multisampled.then(|| image(2)),
                    depth: Some(image(3)),
                    bind_ms,
                };
                let selected = |depth, resolve| {
                    images
                        .render_buffer(depth, resolve)
                        .map(|entry| entry.image.as_raw())
                };
                assert_eq!(
                    selected(false, false),
                    Some(if multisampled { 2 } else { 1 })
                );
                assert_eq!(
                    selected(false, true),
                    multisampled.then_some(if bind_ms { 2 } else { 1 })
                );
                assert_eq!(selected(true, false), Some(3));
                assert_eq!(selected(true, true), None);
                // A pointer and a texture ID name the samples only of a bindTextureMS target.
                assert_eq!(
                    images.color().image.as_raw(),
                    if multisampled && bind_ms { 2 } else { 1 }
                );
                assert!(
                    (TextureImages {
                        depth: None,
                        ..images
                    })
                    .render_buffer(true, false)
                    .is_none()
                );
            }
        }
    }

    /// Outside a callback a plugin gets no command buffer, and no image or buffer.
    #[test]
    fn nothing_is_recorded_outside_a_callback() {
        let mut state = UnityVulkanRecordingState::default();
        assert!(!unsafe { command_recording_state(&mut state, 0) });
        assert_eq!(state.command_buffer, vk::CommandBuffer::null());
        let mut image = UnityVulkanImage::default();
        let mut pointer = 0u64;
        assert!(!unsafe {
            access_texture(
                &mut pointer as *mut u64 as *mut c_void,
                std::ptr::null(),
                vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                vk::PipelineStageFlags::TRANSFER,
                vk::AccessFlags::TRANSFER_WRITE,
                ACCESS_PIPELINE_BARRIER,
                &mut image,
            )
        });
        let config = EventConfig {
            render_pass_precondition: ENSURE_INSIDE,
            graphics_queue_access: 0,
            flags: 0,
        };
        unsafe { configure_event(7, &config) };
        assert_eq!(with_state(|s| s.configs.get(&7).copied()), Some(config));
    }
    #[test]
    fn depth_stencil_publication_copies_stencil_and_retires_in_flight_views() {
        let _gpu_lock = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::VULKAN,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Some(adapter) =
            crate::device::block_on(instance.enumerate_adapters(wgpu::Backends::VULKAN))
                .into_iter()
                .next()
        else {
            return;
        };
        let (device, queue) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                required_features: adapter.features()
                    & (wgpu::Features::TEXTURE_ADAPTER_SPECIFIC_FORMAT_FEATURES
                        | wgpu::Features::DEPTH32FLOAT_STENCIL8),
                required_limits: adapter.limits(),
                ..Default::default()
            }))
            .unwrap();
        let mut plugins = VulkanPlugins::new(&device, &queue).unwrap();
        if !plugins.depth_resolve_supported {
            return;
        }
        for (handle, format) in [
            (901, wgpu::TextureFormat::Depth24PlusStencil8),
            (902, wgpu::TextureFormat::Depth32FloatStencil8),
        ] {
            if !adapter
                .get_texture_format_features(format)
                .flags
                .sample_count_supported(4)
            {
                continue;
            }
            let texture = |samples, width, format| {
                device.create_texture(&wgpu::TextureDescriptor {
                    label: None,
                    size: wgpu::Extent3d {
                        width,
                        height: 3,
                        depth_or_array_layers: 1,
                    },
                    mip_level_count: 1,
                    sample_count: samples,
                    dimension: wgpu::TextureDimension::D2,
                    format,
                    usage: wgpu::TextureUsages::RENDER_ATTACHMENT
                        | if samples == 1 {
                            wgpu::TextureUsages::COPY_SRC
                        } else {
                            wgpu::TextureUsages::empty()
                        },
                    view_formats: &[],
                })
            };
            let source = texture(4, 7, format);
            let destination = texture(1, 7, format);
            // A single-sample source, a size mismatch and a stencil-free destination cannot resolve.
            assert!(!depth_resolve_compatible(&destination, &destination));
            assert!(!depth_resolve_compatible(&source, &texture(1, 9, format)));
            assert!(!depth_resolve_compatible(
                &source,
                &texture(1, 7, wgpu::TextureFormat::Depth32Float)
            ));
            let source_view = source.create_view(&Default::default());
            let destination_view = destination.create_view(&Default::default());
            assert!(plugins.prepare_depth_resolve(
                &adapter,
                &device,
                handle,
                &source_view,
                &destination_view,
                1
            ));
            let resolve = plugins.depth_resolve(handle, 1).unwrap();
            let mut encoder = device.create_command_encoder(&Default::default());
            for (view, depth, stencil) in [(&source_view, 0.25, 197), (&destination_view, 0.75, 17)]
            {
                drop(encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                    color_attachments: &[],
                    depth_stencil_attachment: Some(wgpu::RenderPassDepthStencilAttachment {
                        view,
                        depth_ops: Some(wgpu::Operations {
                            load: wgpu::LoadOp::Clear(depth),
                            store: wgpu::StoreOp::Store,
                        }),
                        stencil_ops: Some(wgpu::Operations {
                            load: wgpu::LoadOp::Clear(stencil),
                            store: wgpu::StoreOp::Store,
                        }),
                    }),
                    ..Default::default()
                }));
            }
            resolve.encode(&mut encoder);
            // Release while the submitted raw pass can still be in flight.
            plugins.release(handle);
            assert!(!plugins.retired.is_empty());
            let download = device.create_buffer(&wgpu::BufferDescriptor {
                label: None,
                size: 256 * 3,
                usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
                mapped_at_creation: false,
            });
            encoder.copy_texture_to_buffer(
                wgpu::TexelCopyTextureInfo {
                    texture: &destination,
                    mip_level: 0,
                    origin: wgpu::Origin3d::ZERO,
                    aspect: wgpu::TextureAspect::StencilOnly,
                },
                wgpu::TexelCopyBufferInfo {
                    buffer: &download,
                    layout: wgpu::TexelCopyBufferLayout {
                        offset: 0,
                        bytes_per_row: Some(256),
                        rows_per_image: Some(3),
                    },
                },
                destination.size(),
            );
            queue.submit([encoder.finish()]);
            let (tx, rx) = std::sync::mpsc::channel();
            download.map_async(wgpu::MapMode::Read, .., move |r| {
                tx.send(r).unwrap();
            });
            device.poll(wgpu::PollType::wait_indefinitely()).unwrap();
            rx.recv().unwrap().unwrap();
            let bytes = download.get_mapped_range(..).unwrap();
            for row in bytes.chunks(256) {
                assert_eq!(&row[..7], &[197; 7]);
            }
            drop(bytes);
            download.unmap();
            plugins.free_retired(1);
            assert!(plugins.retired.is_empty());
        }
    }

    #[test]
    fn owned_image_capabilities_preserve_import_and_initialization_contracts() {
        let _gpu_lock = crate::gpu_test_lock();
        let instance = wgpu::Instance::new(wgpu::InstanceDescriptor {
            backends: wgpu::Backends::VULKAN,
            ..wgpu::InstanceDescriptor::new_without_display_handle_from_env()
        });
        let Some(adapter) =
            crate::device::block_on(instance.enumerate_adapters(wgpu::Backends::VULKAN))
                .into_iter()
                .next()
        else {
            eprintln!("skipped: no Vulkan adapter");
            return;
        };
        let (device, _) =
            crate::device::block_on(adapter.request_device(&wgpu::DeviceDescriptor {
                required_features: adapter.features()
                    & wgpu::Features::TEXTURE_ADAPTER_SPECIFIC_FORMAT_FEATURES,
                required_limits: adapter.limits(),
                ..Default::default()
            }))
            .unwrap();
        let size = wgpu::Extent3d {
            width: 7,
            height: 3,
            depth_or_array_layers: 1,
        };
        let usage = wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::RENDER_ATTACHMENT;
        let expected = vk::ImageUsageFlags::SAMPLED
            | vk::ImageUsageFlags::COLOR_ATTACHMENT
            | vk::ImageUsageFlags::INPUT_ATTACHMENT
            | vk::ImageUsageFlags::TRANSFER_SRC
            | vk::ImageUsageFlags::TRANSFER_DST;
        let hal = unsafe { device.as_hal::<Vulkan>() }.unwrap();
        let supported = unsafe {
            hal.shared_instance()
                .raw_instance()
                .get_physical_device_image_format_properties(
                    hal.raw_physical_device(),
                    vk::Format::R8G8B8A8_UNORM,
                    vk::ImageType::TYPE_2D,
                    vk::ImageTiling::OPTIMAL,
                    expected,
                    vk::ImageCreateFlags::empty(),
                )
        };
        for samples in [1, 4] {
            let texture = device.create_texture(&wgpu::TextureDescriptor {
                label: None,
                size,
                mip_level_count: 1,
                sample_count: samples,
                dimension: wgpu::TextureDimension::D2,
                format: wgpu::TextureFormat::Rgba8Unorm,
                usage,
                view_formats: &[],
            });
            let raw = unsafe { texture.as_hal::<Vulkan>() }.unwrap();
            let extension_supported = supported.as_ref().is_ok_and(|p| {
                p.sample_counts
                    .contains(vk::SampleCountFlags::from_raw(samples))
                    && p.max_extent.width >= size.width
                    && p.max_extent.height >= size.height
            });
            assert_eq!(
                raw.raw_usage(),
                if extension_supported {
                    expected
                } else {
                    vk::ImageUsageFlags::SAMPLED | vk::ImageUsageFlags::COLOR_ATTACHMENT
                }
            );
            // A borrowed image reports the importer's declared minimum, even when the
            // underlying owner has additional allocation capabilities.
            let desc = wgpu::hal::TextureDescriptor {
                label: None,
                size,
                mip_level_count: 1,
                sample_count: samples,
                dimension: wgpu::TextureDimension::D2,
                format: wgpu::TextureFormat::Rgba8Unorm,
                usage: wgpu::TextureUses::RESOURCE,
                memory_flags: wgpu::hal::MemoryFlags::empty(),
                view_formats: Vec::new(),
            };
            let borrowed = unsafe {
                hal.texture_from_raw(
                    raw.raw_handle(),
                    &desc,
                    Some(Box::new(|| {})),
                    wgpu::hal::vulkan::TextureMemory::External,
                )
            };
            assert_eq!(borrowed.raw_usage(), vk::ImageUsageFlags::SAMPLED);
        }
        // A sampled-only 2D image receives COLOR_TARGET internally for initialization.
        // An explicit copy destination and a volume retain their original allocation usages.
        let initialized_2d = if supported.as_ref().is_ok_and(|p| {
            p.sample_counts.contains(vk::SampleCountFlags::TYPE_1)
                && p.max_extent.width >= size.width
                && p.max_extent.height >= size.height
        }) {
            expected
        } else {
            vk::ImageUsageFlags::SAMPLED | vk::ImageUsageFlags::COLOR_ATTACHMENT
        };
        for (dimension, usage, expected) in [
            (
                wgpu::TextureDimension::D2,
                wgpu::TextureUsages::TEXTURE_BINDING,
                initialized_2d,
            ),
            (
                wgpu::TextureDimension::D2,
                wgpu::TextureUsages::TEXTURE_BINDING | wgpu::TextureUsages::COPY_DST,
                vk::ImageUsageFlags::SAMPLED | vk::ImageUsageFlags::TRANSFER_DST,
            ),
            (
                wgpu::TextureDimension::D3,
                usage,
                vk::ImageUsageFlags::SAMPLED
                    | vk::ImageUsageFlags::COLOR_ATTACHMENT
                    | vk::ImageUsageFlags::TRANSFER_DST,
            ),
        ] {
            let texture = device.create_texture(&wgpu::TextureDescriptor {
                label: None,
                size,
                mip_level_count: 1,
                sample_count: 1,
                dimension,
                format: wgpu::TextureFormat::Rgba8Unorm,
                usage,
                view_formats: &[],
            });
            assert_eq!(
                unsafe { texture.as_hal::<Vulkan>() }.unwrap().raw_usage(),
                expected
            );
        }
    }
}
