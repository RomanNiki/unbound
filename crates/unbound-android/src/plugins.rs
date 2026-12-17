//! Android native plugin loader and Unity Native Plugin ABI wiring (`IUnityInterfaces`,
//! `IUnityGraphics`, `IUnityGraphicsVulkan`, `UnityPluginLoad`, `UnityPluginUnload`,
//! `GL.IssuePluginEvent`), reusing `unbound_plugin_api`.
use libloading::Library;
use std::collections::{HashMap, HashSet};
use std::ffi::c_void;
use std::sync::{Mutex, OnceLock};
use unbound_plugin_api::{IUnityInterfaces, device_event};

type JniOnLoadFn = unsafe extern "C" fn(*mut c_void, *mut c_void) -> i32;
type UnityPluginLoadFn = unsafe extern "C" fn(*const IUnityInterfaces);
type UnityPluginUnloadFn = unsafe extern "C" fn();
pub type UnityRenderingEvent = unsafe extern "C" fn(i32);
pub type UnityRenderingEventAndData = unsafe extern "C" fn(i32, *mut c_void);

struct LoadedPlugin {
    name: String,
    _library: Library,
    unload: Option<UnityPluginUnloadFn>,
    legacy_render_event: Option<UnityRenderingEvent>,
}

static LOADED_PLUGINS: OnceLock<Mutex<Vec<LoadedPlugin>>> = OnceLock::new();
static NATIVE_TEXTURES: OnceLock<Mutex<HashMap<u64, usize>>> = OnceLock::new();

fn plugins() -> &'static Mutex<Vec<LoadedPlugin>> {
    LOADED_PLUGINS.get_or_init(|| Mutex::new(Vec::new()))
}

fn native_textures() -> &'static Mutex<HashMap<u64, usize>> {
    NATIVE_TEXTURES.get_or_init(|| Mutex::new(HashMap::new()))
}

extern "C" fn android_plugin_log_sink(log_type: i32, utf8: *const u8, len: i32) {
    if utf8.is_null() || len <= 0 {
        return;
    }
    let slice = unsafe { std::slice::from_raw_parts(utf8, len as usize) };
    let msg = String::from_utf8_lossy(slice);
    if log_type == 0 || log_type == 4 {
        crate::android_log_error(&format!("[IUnityLog] {msg}"));
    } else {
        crate::android_log_info(&format!("[IUnityLog] {msg}"));
    }
}

/// Initializes the shared `IUnityInterfaces` registry for the active Android graphics backend
/// (`RENDERER_VULKAN` or `RENDERER_OPENGLES30`) and routes `IUnityLog` to Android logcat.
pub fn init_graphics_interface(renderer_id: i32) {
    unbound_plugin_api::set_renderer(renderer_id);
    unbound_plugin_api::set_log_sink(Some(android_plugin_log_sink));
}

/// Orders `preloaded` plugins first, followed by any remaining `all_plugins` without duplicates.
pub fn order_plugins_for_load(preloaded: &[String], all_plugins: &[String]) -> Vec<String> {
    let mut seen = HashSet::new();
    let mut ordered = Vec::with_capacity(preloaded.len() + all_plugins.len());
    for name in preloaded.iter().chain(all_plugins.iter()) {
        if seen.insert(name.as_str()) {
            ordered.push(name.clone());
        }
    }
    ordered
}

/// Loads packaged native plugins (preloaded first) via `dlopen`, invoking `JNI_OnLoad(JavaVM*, null)`
/// when exported and `UnityPluginLoad(IUnityInterfaces*)` when exported.
pub fn load_plugins_with_preload(preloaded: &[String], all_plugins: &[String]) {
    let ordered = order_plugins_for_load(preloaded, all_plugins);
    load_plugins(&ordered);
}

/// Loads each packaged native plugin (from `lib/<abi>/`) via `dlopen`, invokes `JNI_OnLoad`
/// (if exported and `JavaVM*` is available), resolves `UnityPluginLoad` / `UnityPluginUnload` /
/// `UnityRenderEvent`, and passes `IUnityInterfaces*`.
pub fn load_plugins(names: &[String]) {
    let interfaces = unbound_plugin_api::interfaces();
    let vm = crate::jni_bridge::java_vm_ptr();
    let mut loaded = plugins().lock().unwrap();
    for name in names {
        if loaded.iter().any(|p| p.name == *name) {
            continue;
        }
        // Prefer loading through Java's `System.loadLibrary` on the app's `ClassLoader` so ART
        // invokes `JNI_OnLoad` with the application ClassLoader active (allowing `FindClass` to
        // resolve app and SDK classes) and without running `JNI_OnLoad` twice.
        let loaded_via_java = crate::jni_bridge::load_native_library_via_java(name);
        // SAFETY: Loading (or retrieving the already-loaded handle of) a packaged shared library
        // from the APK's native library directory.
        let lib = match unsafe { Library::new(name) } {
            Ok(lib) => lib,
            Err(err) => {
                crate::android_log_error(&format!(
                    "Unbound: failed to dlopen plugin {name}: {err}"
                ));
                continue;
            }
        };
        if !loaded_via_java {
            let jni_on_load = unsafe { lib.get::<JniOnLoadFn>(b"JNI_OnLoad\0").ok().map(|s| *s) };
            if let Some(on_load) = jni_on_load
                && !vm.is_null()
            {
                let version = unsafe { on_load(vm, std::ptr::null_mut()) };
                crate::android_log_info(&format!(
                    "Unbound: invoked JNI_OnLoad for {name} (version=0x{version:x})"
                ));
            }
        }
        let load_fn = unsafe {
            lib.get::<UnityPluginLoadFn>(b"UnityPluginLoad\0")
                .ok()
                .map(|s| *s)
        };
        let unload_fn = unsafe {
            lib.get::<UnityPluginUnloadFn>(b"UnityPluginUnload\0")
                .ok()
                .map(|s| *s)
        };
        let legacy_render_event = unsafe {
            lib.get::<UnityRenderingEvent>(b"UnityRenderEvent\0")
                .ok()
                .map(|s| *s)
        };
        if let Some(load) = load_fn {
            unsafe { load(interfaces) };
        }
        crate::android_log_info(&format!("Unbound: loaded native plugin {name}"));
        loaded.push(LoadedPlugin {
            name: name.clone(),
            _library: lib,
            unload: unload_fn,
            legacy_render_event,
        });
    }
}

/// Ensures a packaged native plugin `.so` (e.g. `libFirebaseCppApp-12_3_0.so`) has been loaded
/// through Java's `System.loadLibrary` (so ART invokes `JNI_OnLoad` with the application
/// `ClassLoader`) and `UnityPluginLoad` before its first managed P/Invoke, returning the
/// `dlopen` handle for .NET's `DllImportResolver` (or null on failure).
#[cfg(unix)]
pub fn ensure_plugin_loaded_handle(so_name: &str) -> *mut c_void {
    let already_loaded = {
        let loaded = plugins().lock().unwrap();
        loaded.iter().any(|p| p.name == so_name)
    };
    if !already_loaded {
        let interfaces = unbound_plugin_api::interfaces();
        let vm = crate::jni_bridge::java_vm_ptr();
        let loaded_via_java = crate::jni_bridge::load_native_library_via_java(so_name);
        let lib = match unsafe { Library::new(so_name) } {
            Ok(lib) => lib,
            Err(err) => {
                crate::android_log_warn(&format!(
                    "Unbound: on-demand dlopen({so_name}) failed: {err}"
                ));
                return std::ptr::null_mut();
            }
        };
        if !loaded_via_java {
            let jni_on_load = unsafe { lib.get::<JniOnLoadFn>(b"JNI_OnLoad\0").ok().map(|s| *s) };
            if let Some(on_load) = jni_on_load
                && !vm.is_null()
            {
                let version = unsafe { on_load(vm, std::ptr::null_mut()) };
                crate::android_log_info(&format!(
                    "Unbound: invoked JNI_OnLoad for {so_name} (version=0x{version:x})"
                ));
            }
        }
        let load_fn = unsafe {
            lib.get::<UnityPluginLoadFn>(b"UnityPluginLoad\0")
                .ok()
                .map(|s| *s)
        };
        let unload_fn = unsafe {
            lib.get::<UnityPluginUnloadFn>(b"UnityPluginUnload\0")
                .ok()
                .map(|s| *s)
        };
        let legacy_render_event = unsafe {
            lib.get::<UnityRenderingEvent>(b"UnityRenderEvent\0")
                .ok()
                .map(|s| *s)
        };
        let inserted = {
            let mut loaded = plugins().lock().unwrap();
            if loaded.iter().any(|p| p.name == so_name) {
                false
            } else {
                loaded.push(LoadedPlugin {
                    name: so_name.to_string(),
                    _library: lib,
                    unload: unload_fn,
                    legacy_render_event,
                });
                true
            }
        };
        if inserted {
            if let Some(load) = load_fn {
                unsafe { load(interfaces) };
            }
            crate::android_log_info(&format!(
                "Unbound: loaded native plugin on-demand {so_name}"
            ));
        }
    }
    let Ok(c_name) = std::ffi::CString::new(so_name) else {
        return std::ptr::null_mut();
    };
    let handle = unsafe { libc::dlopen(c_name.as_ptr(), libc::RTLD_LAZY | libc::RTLD_LOCAL) };
    #[cfg(target_os = "android")]
    crate::managed_host::restore_coreclr_signals_if_preempted();
    handle
}

#[cfg(not(unix))]
pub fn ensure_plugin_loaded_handle(_so_name: &str) -> *mut c_void {
    std::ptr::null_mut()
}

/// Notifies registered plugin device callbacks of `kUnityGfxDeviceEventInitialize`.
pub fn notify_device_initialized() {
    unbound_plugin_api::send_device_event(device_event::INITIALIZE);
}

/// Notifies registered plugin device callbacks of `kUnityGfxDeviceEventBeforeReset` (surface loss).
pub fn notify_before_reset() {
    unbound_plugin_api::send_device_event(device_event::BEFORE_RESET);
}

/// Notifies registered plugin device callbacks of `kUnityGfxDeviceEventAfterReset` (surface recreated).
pub fn notify_after_reset() {
    unbound_plugin_api::send_device_event(device_event::AFTER_RESET);
}

/// Shuts down device callbacks and invokes `UnityPluginUnload` on every loaded plugin.
pub fn shutdown_plugins() {
    unbound_plugin_api::shutdown();
    let mut loaded = plugins().lock().unwrap();
    for plugin in loaded.drain(..).rev() {
        if let Some(unload) = plugin.unload {
            unsafe { unload() };
        }
    }
}

/// Invokes a `GL.IssuePluginEvent` callback directly from the render stream.
///
/// # Safety
/// `callback` must be a valid `UnityRenderingEvent` function pointer returned by a loaded plugin.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_issue_plugin_event(
    callback: Option<UnityRenderingEvent>,
    event_id: i32,
) {
    if let Some(cb) = callback {
        unsafe { cb(event_id) };
    }
}

pub unsafe fn issue_plugin_event(callback: Option<UnityRenderingEvent>, event_id: i32) {
    unsafe { unbound_issue_plugin_event(callback, event_id) };
}

/// Invokes a `GL.IssuePluginEventAndData` callback directly from the render stream.
///
/// # Safety
/// `callback` must be a valid `UnityRenderingEventAndData` function pointer.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_issue_plugin_event_and_data(
    callback: Option<UnityRenderingEventAndData>,
    event_id: i32,
    data: *mut c_void,
) {
    if let Some(cb) = callback {
        unsafe { cb(event_id, data) };
    }
}

pub unsafe fn issue_plugin_event_and_data(
    callback: Option<UnityRenderingEventAndData>,
    event_id: i32,
    data: *mut c_void,
) {
    unsafe { unbound_issue_plugin_event_and_data(callback, event_id, data) };
}

/// Invokes legacy `UnityRenderEvent(event_id)` on all loaded plugins exporting it.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_issue_legacy_plugin_event(event_id: i32) {
    let callbacks: Vec<UnityRenderingEvent> = plugins()
        .lock()
        .unwrap()
        .iter()
        .filter_map(|p| p.legacy_render_event)
        .collect();
    for cb in callbacks {
        unsafe { cb(event_id) };
    }
}

/// Registers a native Vulkan/GLES texture handle backing `Texture2D.GetNativeTexturePtr()`.
pub fn register_native_texture_ptr(texture_id: u64, native_ptr: *mut c_void) {
    if let Ok(mut map) = native_textures().lock() {
        map.insert(texture_id, native_ptr as usize);
    }
}

/// Unregisters a native texture handle when destroyed.
pub fn unregister_native_texture_ptr(texture_id: u64) {
    if let Ok(mut map) = native_textures().lock() {
        map.remove(&texture_id);
    }
}

/// C-ABI lookup for `Texture2D.GetNativeTexturePtr()` on Android.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_get_native_texture_ptr(texture_id: u64) -> *mut c_void {
    native_textures()
        .lock()
        .ok()
        .and_then(|m| m.get(&texture_id).copied())
        .unwrap_or(0) as *mut c_void
}

/// Exposes `IUnityInterfaces*` to managed/native callers via C ABI.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_get_unity_interfaces() -> *const IUnityInterfaces {
    unbound_plugin_api::interfaces()
}

/// Invokes a plugin's `UnityPluginLoad(IUnityInterfaces*)` function pointer from managed code.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_plugin_load(load_fn: *const c_void) {
    if !load_fn.is_null() {
        let f: UnityPluginLoadFn = unsafe { std::mem::transmute(load_fn) };
        unsafe { f(unbound_plugin_api::interfaces()) };
    }
}

/// Invokes a `GL.IssuePluginEvent` callback from managed code (`UnityEngine.GL`).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_issue_plugin_event(callback: usize, event_id: i32) {
    if callback != 0 {
        let f: UnityRenderingEvent = unsafe { std::mem::transmute(callback) };
        unsafe { issue_plugin_event(Some(f), event_id) };
    }
}

/// Invokes a `CommandBuffer.IssuePluginEventAndData` callback from managed code.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_android_issue_plugin_event_and_data(
    callback: usize,
    event_id: i32,
    data: *mut c_void,
) {
    if callback != 0 {
        let f: UnityRenderingEventAndData = unsafe { std::mem::transmute(callback) };
        unsafe { issue_plugin_event_and_data(Some(f), event_id, data) };
    }
}

/// Android `IUnityGraphicsVulkan` / `IUnityGraphicsVulkanV2` bridge sharing the canonical C ABI
/// definitions from `unbound_plugin_api::vulkan` and providing `Instance()`, `ConfigureEvent()`,
/// `CommandRecordingState()`, `AccessTexture()`, `AccessTextureByID()`, `AccessBuffer()`,
/// `EnsureOutsideRenderPass()`, and `EnsureInsideRenderPass()`.
pub mod vulkan {
    use ash::vk;
    use std::collections::HashMap;
    use std::ffi::{c_char, c_void};
    use std::sync::Mutex;
    use unbound_plugin_api::guid;
    pub use unbound_plugin_api::vulkan::{
        EventConfig, IUnityGraphicsVulkan, IUnityGraphicsVulkanV2, InitCallback, QueueCallback,
        UnityVulkanBuffer, UnityVulkanImage, UnityVulkanInstance, UnityVulkanMemory,
        UnityVulkanRecordingState,
        render_pass_precondition::{DONT_CARE, ENSURE_INSIDE, ENSURE_OUTSIDE},
        resource_access::{OBSERVE_ONLY, PIPELINE_BARRIER, RECREATE},
    };

    /// Registered Vulkan image metadata backing `AccessTexture` and `AccessTextureByID`.
    #[derive(Clone, Copy, Debug)]
    pub struct RegisteredVulkanImage {
        pub image: vk::Image,
        pub resting_layout: vk::ImageLayout,
        pub aspect: vk::ImageAspectFlags,
        pub usage: vk::ImageUsageFlags,
        pub format: vk::Format,
        pub extent: vk::Extent3D,
        pub image_type: vk::ImageType,
        pub samples: vk::SampleCountFlags,
        pub layers: i32,
        pub mip_count: i32,
    }

    /// Registered Vulkan buffer metadata backing `AccessBuffer`.
    #[derive(Clone, Copy, Debug)]
    pub struct RegisteredVulkanBuffer {
        pub buffer: vk::Buffer,
        pub size_in_bytes: usize,
        pub usage: vk::BufferUsageFlags,
    }

    /// Recorded layout transition performed during a plugin callback scope.
    #[derive(Clone, Copy, Debug, PartialEq, Eq)]
    pub struct LayoutTransition {
        pub image: vk::Image,
        pub mip_level: u32,
        pub array_layer: u32,
        pub old_layout: vk::ImageLayout,
        pub new_layout: vk::ImageLayout,
        pub stages: vk::PipelineStageFlags,
        pub access_flags: vk::AccessFlags,
    }

    /// Input describing the active command recording scope for a plugin render event.
    #[derive(Clone, Copy, Debug)]
    pub struct RecordingScopeConfig {
        pub command_buffer: vk::CommandBuffer,
        pub command_buffer_level: vk::CommandBufferLevel,
        pub render_pass: vk::RenderPass,
        pub framebuffer: vk::Framebuffer,
        pub inside_render_pass: bool,
        pub current_frame_number: u64,
        pub safe_frame_number: u64,
    }

    /// Summary returned by [`end_recording_scope`] describing all barriers and pass transitions
    /// executed during the plugin callback.
    #[derive(Debug, Default)]
    pub struct FinishedRecording {
        pub segments: Vec<(vk::CommandBuffer, bool)>,
        pub transitions: Vec<LayoutTransition>,
        pub pass_transitions: u32,
        pub accessed_images: Vec<vk::Image>,
        pub accessed_buffers: Vec<vk::Buffer>,
    }

    #[derive(Clone, Copy)]
    struct TrackedLayout {
        aspect: vk::ImageAspectFlags,
        current: vk::ImageLayout,
        resting: vk::ImageLayout,
    }

    struct LiveDevice {
        device: ash::Device,
        pool: vk::CommandPool,
        pipeline_cache: vk::PipelineCache,
    }

    struct ActiveScope {
        command_buffer: vk::CommandBuffer,
        command_buffer_level: vk::CommandBufferLevel,
        render_pass: vk::RenderPass,
        framebuffer: vk::Framebuffer,
        inside_render_pass: bool,
        current_frame_number: u64,
        safe_frame_number: u64,
        segments: Vec<(vk::CommandBuffer, bool)>,
        layouts: HashMap<(vk::Image, u32, u32), TrackedLayout>,
        transitions: Vec<LayoutTransition>,
        pass_transitions: u32,
        accessed_images: Vec<vk::Image>,
        accessed_buffers: Vec<vk::Buffer>,
    }

    #[derive(Default)]
    struct VulkanPluginState {
        instance: UnityVulkanInstance,
        live_device: Option<LiveDevice>,
        configs: HashMap<i32, EventConfig>,
        textures_by_ptr: HashMap<usize, RegisteredVulkanImage>,
        textures_by_id: HashMap<u32, RegisteredVulkanImage>,
        buffers_by_ptr: HashMap<usize, RegisteredVulkanBuffer>,
        scope: Option<ActiveScope>,
    }

    static STATE: Mutex<Option<VulkanPluginState>> = Mutex::new(None);

    fn with_state<R>(f: impl FnOnce(&mut VulkanPluginState) -> R) -> R {
        let mut guard = STATE.lock().unwrap_or_else(|p| p.into_inner());
        let state = guard.get_or_insert_with(VulkanPluginState::default);
        f(state)
    }

    impl ActiveScope {
        fn switch_render_pass(&mut self, inside: bool, live: Option<&LiveDevice>) -> bool {
            if self.inside_render_pass == inside {
                return true;
            }
            if inside && self.render_pass == vk::RenderPass::null() {
                return false;
            }
            if let Some(live) = live
                && self.command_buffer != vk::CommandBuffer::null()
            {
                // End the current secondary command buffer and allocate a fresh one matching the
                // new render pass state, matching desktop's recording-state invalidation semantics.
                let _ = unsafe { live.device.end_command_buffer(self.command_buffer) };
                let alloc = vk::CommandBufferAllocateInfo::default()
                    .command_pool(live.pool)
                    .level(vk::CommandBufferLevel::SECONDARY)
                    .command_buffer_count(1);
                if let Ok(cbs) = unsafe { live.device.allocate_command_buffers(&alloc) }
                    && let Some(&next_cb) = cbs.first()
                {
                    let mut inheritance = vk::CommandBufferInheritanceInfo::default();
                    let mut flags = vk::CommandBufferUsageFlags::ONE_TIME_SUBMIT;
                    if inside {
                        inheritance = inheritance
                            .render_pass(self.render_pass)
                            .framebuffer(self.framebuffer)
                            .subpass(0);
                        flags |= vk::CommandBufferUsageFlags::RENDER_PASS_CONTINUE;
                    }
                    let begin = vk::CommandBufferBeginInfo::default()
                        .flags(flags)
                        .inheritance_info(&inheritance);
                    if unsafe { live.device.begin_command_buffer(next_cb, &begin) }.is_ok() {
                        self.command_buffer = next_cb;
                        self.segments.push((next_cb, inside));
                    }
                }
            }
            self.inside_render_pass = inside;
            self.pass_transitions += 1;
            true
        }

        fn record_image_barrier(
            &mut self,
            entry: RegisteredVulkanImage,
            sub: Option<&vk::ImageSubresource>,
            target_layout: vk::ImageLayout,
            stages: vk::PipelineStageFlags,
            access_flags: vk::AccessFlags,
            live: Option<&LiveDevice>,
        ) -> bool {
            let mips_total = entry.mip_count.max(1) as u32;
            let layers_total = entry.layers.max(1) as u32;
            let (mips, layers) = match sub {
                Some(s) => {
                    if s.mip_level >= mips_total || s.array_layer >= layers_total {
                        return false;
                    }
                    (
                        s.mip_level..s.mip_level + 1,
                        s.array_layer..s.array_layer + 1,
                    )
                }
                None => (0..mips_total, 0..layers_total),
            };

            let was_inside = self.inside_render_pass;
            if was_inside {
                self.switch_render_pass(false, live);
            }

            let mut vk_barriers = Vec::new();
            for mip in mips {
                for layer in layers.clone() {
                    let tracked =
                        self.layouts
                            .entry((entry.image, mip, layer))
                            .or_insert(TrackedLayout {
                                aspect: entry.aspect,
                                current: entry.resting_layout,
                                resting: entry.resting_layout,
                            });
                    let old_layout = tracked.current;
                    self.transitions.push(LayoutTransition {
                        image: entry.image,
                        mip_level: mip,
                        array_layer: layer,
                        old_layout,
                        new_layout: target_layout,
                        stages,
                        access_flags,
                    });
                    if live.is_some() {
                        vk_barriers.push(
                            vk::ImageMemoryBarrier::default()
                                .src_access_mask(
                                    vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE,
                                )
                                .dst_access_mask(access_flags)
                                .old_layout(old_layout)
                                .new_layout(target_layout)
                                .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
                                .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
                                .image(entry.image)
                                .subresource_range(vk::ImageSubresourceRange {
                                    aspect_mask: entry.aspect,
                                    base_mip_level: mip,
                                    level_count: 1,
                                    base_array_layer: layer,
                                    layer_count: 1,
                                }),
                        );
                    }
                    tracked.current = target_layout;
                }
            }

            if let Some(live) = live
                && self.command_buffer != vk::CommandBuffer::null()
                && !vk_barriers.is_empty()
            {
                unsafe {
                    live.device.cmd_pipeline_barrier(
                        self.command_buffer,
                        vk::PipelineStageFlags::ALL_COMMANDS,
                        stages | vk::PipelineStageFlags::TOP_OF_PIPE,
                        vk::DependencyFlags::empty(),
                        &[],
                        &[],
                        &vk_barriers,
                    );
                }
            }

            if was_inside {
                self.switch_render_pass(true, live);
            }
            true
        }

        fn restore_resting_layouts(&mut self, live: Option<&LiveDevice>) {
            let needs_restore = self.layouts.values().any(|t| t.current != t.resting);
            if !needs_restore {
                return;
            }
            if self.inside_render_pass {
                self.switch_render_pass(false, live);
            }
            let mut vk_barriers = Vec::new();
            for (&(image, mip, layer), tracked) in &mut self.layouts {
                if tracked.current == tracked.resting {
                    continue;
                }
                let old_layout = tracked.current;
                let new_layout = tracked.resting;
                self.transitions.push(LayoutTransition {
                    image,
                    mip_level: mip,
                    array_layer: layer,
                    old_layout,
                    new_layout,
                    stages: vk::PipelineStageFlags::ALL_COMMANDS,
                    access_flags: vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE,
                });
                if live.is_some() {
                    vk_barriers.push(
                        vk::ImageMemoryBarrier::default()
                            .src_access_mask(
                                vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE,
                            )
                            .dst_access_mask(
                                vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE,
                            )
                            .old_layout(old_layout)
                            .new_layout(new_layout)
                            .src_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
                            .dst_queue_family_index(vk::QUEUE_FAMILY_IGNORED)
                            .image(image)
                            .subresource_range(vk::ImageSubresourceRange {
                                aspect_mask: tracked.aspect,
                                base_mip_level: mip,
                                level_count: 1,
                                base_array_layer: layer,
                                layer_count: 1,
                            }),
                    );
                }
                tracked.current = new_layout;
            }
            if let Some(live) = live
                && self.command_buffer != vk::CommandBuffer::null()
                && !vk_barriers.is_empty()
            {
                unsafe {
                    live.device.cmd_pipeline_barrier(
                        self.command_buffer,
                        vk::PipelineStageFlags::ALL_COMMANDS,
                        vk::PipelineStageFlags::ALL_COMMANDS,
                        vk::DependencyFlags::empty(),
                        &[],
                        &[],
                        &vk_barriers,
                    );
                }
            }
        }
    }

    fn log_unsupported_once(flag: &std::sync::atomic::AtomicBool, message: &str) {
        if !flag.swap(true, std::sync::atomic::Ordering::Relaxed) {
            crate::android_log_warn(message);
        }
    }

    unsafe extern "C" fn intercept_initialization(_: InitCallback, _: *mut c_void) -> bool {
        static WARNED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
        log_unsupported_once(
            &WARNED,
            "Unbound: IUnityGraphicsVulkan::InterceptInitialization is not supported on Android Vulkan",
        );
        false
    }
    unsafe extern "C" fn add_intercept_initialization(
        _: InitCallback,
        _: *mut c_void,
        _: i32,
    ) -> bool {
        static WARNED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
        log_unsupported_once(
            &WARNED,
            "Unbound: IUnityGraphicsVulkanV2::AddInterceptInitialization is not supported on Android Vulkan",
        );
        false
    }
    unsafe extern "C" fn remove_intercept_initialization(_: InitCallback) -> bool {
        false
    }
    unsafe extern "C" fn intercept_vulkan_api(
        _: *const c_char,
        _: vk::PFN_vkVoidFunction,
    ) -> vk::PFN_vkVoidFunction {
        static WARNED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
        log_unsupported_once(
            &WARNED,
            "Unbound: IUnityGraphicsVulkan::InterceptVulkanAPI is not supported on Android Vulkan",
        );
        None
    }

    unsafe extern "C" fn configure_event(id: i32, config: *const EventConfig) {
        let Some(cfg) = (unsafe { config.as_ref() }).copied() else {
            return;
        };
        with_state(|s| {
            s.configs.insert(id, cfg);
        });
    }

    unsafe extern "C" fn instance() -> UnityVulkanInstance {
        with_state(|s| s.instance)
    }

    unsafe extern "C" fn command_recording_state(
        out: *mut UnityVulkanRecordingState,
        _queue_access: i32,
    ) -> bool {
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
            let in_pass = scope.inside_render_pass && scope.render_pass != vk::RenderPass::null();
            *out = UnityVulkanRecordingState {
                command_buffer: scope.command_buffer,
                command_buffer_level: scope.command_buffer_level,
                render_pass: if in_pass {
                    scope.render_pass
                } else {
                    vk::RenderPass::null()
                },
                framebuffer: if in_pass {
                    scope.framebuffer
                } else {
                    vk::Framebuffer::null()
                },
                sub_pass_index: 0,
                current_frame_number: scope.current_frame_number,
                safe_frame_number: scope.safe_frame_number,
                reserved: [0; 4],
            };
            true
        })
    }

    fn access_image_impl(
        find: impl FnOnce(&VulkanPluginState) -> Option<RegisteredVulkanImage>,
        sub: *const vk::ImageSubresource,
        layout: vk::ImageLayout,
        stages: vk::PipelineStageFlags,
        access_flags: vk::AccessFlags,
        mode: i32,
        out: *mut UnityVulkanImage,
    ) -> bool {
        let Some(out) = (unsafe { out.as_mut() }) else {
            return false;
        };
        let sub = unsafe { sub.as_ref() };
        with_state(|s| {
            let Some(entry) = find(s) else {
                return false;
            };
            let live = s.live_device.as_ref();
            let Some(scope) = s.scope.as_mut() else {
                return false;
            };
            match mode {
                OBSERVE_ONLY => {}
                PIPELINE_BARRIER => {
                    if !scope.record_image_barrier(entry, sub, layout, stages, access_flags, live) {
                        return false;
                    }
                }
                _ => return false,
            }
            if !scope.accessed_images.contains(&entry.image) {
                scope.accessed_images.push(entry.image);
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
                mip_count: entry.mip_count,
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
        access_image_impl(
            |s| s.textures_by_ptr.get(&(texture as usize)).copied(),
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
        access_image_impl(
            |s| s.textures_by_id.get(&id).copied(),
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
        let Some(out) = (unsafe { out.as_mut() }) else {
            return false;
        };
        with_state(|s| {
            let Some(&entry) = s.buffers_by_ptr.get(&(buffer as usize)) else {
                return false;
            };
            let live = s.live_device.as_ref();
            let Some(scope) = s.scope.as_mut() else {
                return false;
            };
            match mode {
                OBSERVE_ONLY => {}
                PIPELINE_BARRIER => {
                    let was_inside = scope.inside_render_pass;
                    if was_inside {
                        scope.switch_render_pass(false, live);
                    }
                    if let Some(live) = live
                        && scope.command_buffer != vk::CommandBuffer::null()
                    {
                        let barrier = vk::MemoryBarrier::default()
                            .src_access_mask(
                                vk::AccessFlags::MEMORY_READ | vk::AccessFlags::MEMORY_WRITE,
                            )
                            .dst_access_mask(access_flags);
                        unsafe {
                            live.device.cmd_pipeline_barrier(
                                scope.command_buffer,
                                vk::PipelineStageFlags::ALL_COMMANDS,
                                stages | vk::PipelineStageFlags::TOP_OF_PIPE,
                                vk::DependencyFlags::empty(),
                                &[barrier],
                                &[],
                                &[],
                            );
                        }
                    }
                    if was_inside {
                        scope.switch_render_pass(true, live);
                    }
                }
                _ => return false,
            }
            if !scope.accessed_buffers.contains(&entry.buffer) {
                scope.accessed_buffers.push(entry.buffer);
            }
            *out = UnityVulkanBuffer {
                buffer: entry.buffer,
                size_in_bytes: entry.size_in_bytes,
                usage: entry.usage,
                ..Default::default()
            };
            true
        })
    }

    unsafe extern "C" fn ensure_outside_render_pass() {
        with_state(|s| {
            let live = s.live_device.as_ref();
            if let Some(scope) = s.scope.as_mut() {
                scope.switch_render_pass(false, live);
            }
        });
    }

    unsafe extern "C" fn ensure_inside_render_pass() {
        with_state(|s| {
            let live = s.live_device.as_ref();
            if let Some(scope) = s.scope.as_mut() {
                scope.switch_render_pass(true, live);
            }
        });
    }

    unsafe extern "C" fn access_queue(_: QueueCallback, _: i32, _: *mut c_void, _: bool) {
        static WARNED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
        log_unsupported_once(
            &WARNED,
            "Unbound: IUnityGraphicsVulkan::AccessQueue is not supported on Android Vulkan",
        );
    }
    unsafe extern "C" fn configure_swapchain(_: *const c_void) -> bool {
        static WARNED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
        log_unsupported_once(
            &WARNED,
            "Unbound: IUnityGraphicsVulkan::ConfigureSwapchain is not supported on Android Vulkan",
        );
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

    static V1: IUnityGraphicsVulkan = V1_FUNCTIONS;
    static V2: IUnityGraphicsVulkanV2 = IUnityGraphicsVulkanV2 {
        v1: V1_FUNCTIONS,
        add_intercept_initialization,
        remove_intercept_initialization,
    };

    /// Registers the active Vulkan instance/device handles and exposes `IUnityGraphicsVulkan`
    /// and `IUnityGraphicsVulkanV2` through `IUnityInterfaces`.
    pub fn provide(handles: UnityVulkanInstance) {
        with_state(|s| s.instance = handles);
        unbound_plugin_api::provide(guid::GRAPHICS_VULKAN, &V1 as *const _ as usize);
        unbound_plugin_api::provide(guid::GRAPHICS_VULKAN_V2, &V2 as *const _ as usize);
    }

    /// Attaches the live `ash::Device`, transient `vk::CommandPool`, and `vk::PipelineCache`
    /// owned by `AndroidRenderer` for real Vulkan command buffer and barrier recording.
    pub fn attach_device(
        device: ash::Device,
        pool: vk::CommandPool,
        pipeline_cache: vk::PipelineCache,
    ) {
        with_state(|s| {
            s.live_device = Some(LiveDevice {
                device,
                pool,
                pipeline_cache,
            });
        });
    }

    /// Releases the attached Vulkan command pool and pipeline cache on renderer teardown.
    pub fn detach_device() {
        let prev = with_state(|s| {
            s.scope = None;
            s.live_device.take()
        });
        if let Some(live) = prev {
            unsafe {
                if live.pool != vk::CommandPool::null() {
                    live.device.destroy_command_pool(live.pool, None);
                }
                if live.pipeline_cache != vk::PipelineCache::null() {
                    live.device
                        .destroy_pipeline_cache(live.pipeline_cache, None);
                }
            }
        }
    }

    /// Returns the configured [`EventConfig`] for a plugin event ID (defaults to `DONT_CARE`).
    pub fn event_config(event_id: i32) -> EventConfig {
        with_state(|s| s.configs.get(&event_id).copied().unwrap_or_default())
    }

    /// Registers a Vulkan texture for `AccessTexture` / `AccessTextureByID`.
    pub fn register_texture(native_ptr: usize, texture_id: u32, image: RegisteredVulkanImage) {
        with_state(|s| {
            if native_ptr != 0 {
                s.textures_by_ptr.insert(native_ptr, image);
            }
            if texture_id != 0 {
                s.textures_by_id.insert(texture_id, image);
            }
        });
    }

    /// Unregisters a destroyed Vulkan texture.
    pub fn unregister_texture(native_ptr: usize, texture_id: u32) {
        with_state(|s| {
            if native_ptr != 0 {
                s.textures_by_ptr.remove(&native_ptr);
            }
            if texture_id != 0 {
                s.textures_by_id.remove(&texture_id);
            }
        });
    }

    /// Registers a Vulkan buffer for `AccessBuffer`.
    pub fn register_buffer(native_ptr: usize, buffer: RegisteredVulkanBuffer) {
        with_state(|s| {
            if native_ptr != 0 {
                s.buffers_by_ptr.insert(native_ptr, buffer);
            }
        });
    }

    /// Unregisters a destroyed Vulkan buffer.
    pub fn unregister_buffer(native_ptr: usize) {
        with_state(|s| {
            if native_ptr != 0 {
                s.buffers_by_ptr.remove(&native_ptr);
            }
        });
    }

    /// Enters an active plugin recording scope for `CommandRecordingState`, `AccessTexture`,
    /// `EnsureOutsideRenderPass`, and `EnsureInsideRenderPass`.
    pub fn begin_recording_scope(cfg: RecordingScopeConfig) {
        with_state(|s| {
            let mut segments = Vec::new();
            if cfg.command_buffer != vk::CommandBuffer::null() {
                segments.push((cfg.command_buffer, cfg.inside_render_pass));
            }
            s.scope = Some(ActiveScope {
                command_buffer: cfg.command_buffer,
                command_buffer_level: cfg.command_buffer_level,
                render_pass: cfg.render_pass,
                framebuffer: cfg.framebuffer,
                inside_render_pass: cfg.inside_render_pass,
                current_frame_number: cfg.current_frame_number,
                safe_frame_number: cfg.safe_frame_number,
                segments,
                layouts: HashMap::new(),
                transitions: Vec::new(),
                pass_transitions: 0,
                accessed_images: Vec::new(),
                accessed_buffers: Vec::new(),
            });
        });
    }

    /// Exits the active recording scope, restoring all modified subresources back to their
    /// resting layouts and ending any open secondary command buffer.
    pub fn end_recording_scope() -> Option<FinishedRecording> {
        with_state(|s| {
            let mut scope = s.scope.take()?;
            let live = s.live_device.as_ref();
            scope.restore_resting_layouts(live);
            if let Some(live) = live
                && scope.command_buffer != vk::CommandBuffer::null()
            {
                let _ = unsafe { live.device.end_command_buffer(scope.command_buffer) };
            }
            Some(FinishedRecording {
                segments: scope.segments,
                transitions: scope.transitions,
                pass_transitions: scope.pass_transitions,
                accessed_images: scope.accessed_images,
                accessed_buffers: scope.accessed_buffers,
            })
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicI32, AtomicUsize, Ordering};
    use unbound_plugin_api::{IUnityGraphics, RENDERER_VULKAN, guid};

    #[test]
    fn android_plugin_interfaces_expose_graphics_log_profiler_memory_and_events() {
        init_graphics_interface(RENDERER_VULKAN);
        let table = unsafe { &*unbound_get_unity_interfaces() };
        let gfx_ptr = (table.get_interface_split)(guid::GRAPHICS.high, guid::GRAPHICS.low)
            as *const IUnityGraphics;
        assert!(!gfx_ptr.is_null());
        let renderer = unsafe { ((*gfx_ptr).get_renderer)() };
        assert_eq!(renderer, RENDERER_VULKAN);

        assert!(!(table.get_interface_split)(guid::LOG.high, guid::LOG.low).is_null());
        assert!(!(table.get_interface_split)(guid::PROFILER.high, guid::PROFILER.low).is_null());
        assert!(
            !(table.get_interface_split)(guid::PROFILER_V2.high, guid::PROFILER_V2.low).is_null()
        );
        assert!(
            !(table.get_interface_split)(guid::MEMORY_MANAGER.high, guid::MEMORY_MANAGER.low)
                .is_null()
        );
        assert!(
            !(table.get_interface_split)(guid::EVENT_QUEUE.high, guid::EVENT_QUEUE.low).is_null()
        );
    }

    static SEEN_EVENT: AtomicI32 = AtomicI32::new(0);
    static SEEN_DATA: AtomicUsize = AtomicUsize::new(0);

    unsafe extern "C" fn record_event(event_id: i32) {
        SEEN_EVENT.store(event_id, Ordering::SeqCst);
    }

    unsafe extern "C" fn record_event_and_data(event_id: i32, data: *mut c_void) {
        SEEN_EVENT.store(event_id, Ordering::SeqCst);
        SEEN_DATA.store(data as usize, Ordering::SeqCst);
    }

    #[test]
    fn issue_plugin_event_and_native_texture_ptr_work() {
        unsafe { issue_plugin_event(Some(record_event), 42) };
        assert_eq!(SEEN_EVENT.load(Ordering::SeqCst), 42);

        let sentinel = 0xCAFE_BABEusize as *mut c_void;
        unsafe { issue_plugin_event_and_data(Some(record_event_and_data), 99, sentinel) };
        assert_eq!(SEEN_EVENT.load(Ordering::SeqCst), 99);
        assert_eq!(SEEN_DATA.load(Ordering::SeqCst), 0xCAFE_BABE);

        register_native_texture_ptr(7, sentinel);
        assert_eq!(unbound_get_native_texture_ptr(7), sentinel);
        unregister_native_texture_ptr(7);
        assert!(unbound_get_native_texture_ptr(7).is_null());
    }

    #[test]
    fn preload_order_places_preloaded_plugins_first_without_duplicates() {
        let ordered = order_plugins_for_load(
            &["libfirebase.so".into(), "libfmod.so".into()],
            &[
                "libcustom.so".into(),
                "libfirebase.so".into(),
                "libfmod.so".into(),
            ],
        );
        assert_eq!(
            ordered,
            vec!["libfirebase.so", "libfmod.so", "libcustom.so"]
        );
    }

    #[test]
    fn vulkan_interface_instance_recording_state_pass_and_access_texture_transitions() {
        use ash::vk::{self, Handle};
        use vulkan::{
            EventConfig, IUnityGraphicsVulkan, IUnityGraphicsVulkanV2, OBSERVE_ONLY,
            PIPELINE_BARRIER, RECREATE, RecordingScopeConfig, RegisteredVulkanBuffer,
            RegisteredVulkanImage, UnityVulkanBuffer, UnityVulkanImage, UnityVulkanInstance,
            UnityVulkanRecordingState,
        };

        let handles = UnityVulkanInstance {
            pipeline_cache: vk::PipelineCache::from_raw(0x11),
            instance: vk::Instance::from_raw(0x22),
            physical_device: vk::PhysicalDevice::from_raw(0x33),
            device: vk::Device::from_raw(0x44),
            graphics_queue: vk::Queue::from_raw(0x55),
            get_instance_proc_addr: None,
            queue_family_index: 2,
            reserved: [0; 8],
        };
        vulkan::provide(handles);

        let table = unsafe { &*unbound_get_unity_interfaces() };
        let v1_ptr =
            (table.get_interface_split)(guid::GRAPHICS_VULKAN.high, guid::GRAPHICS_VULKAN.low)
                as *const IUnityGraphicsVulkan;
        let v2_ptr = (table.get_interface_split)(
            guid::GRAPHICS_VULKAN_V2.high,
            guid::GRAPHICS_VULKAN_V2.low,
        ) as *const IUnityGraphicsVulkanV2;
        assert!(!v1_ptr.is_null());
        assert!(!v2_ptr.is_null());
        let v1 = unsafe { &*v1_ptr };
        let v2 = unsafe { &*v2_ptr };

        // Verify Instance() returns extracted handles on both V1 and V2.
        let got = unsafe { (v1.instance)() };
        assert_eq!(got.instance.as_raw(), 0x22);
        assert_eq!(got.physical_device.as_raw(), 0x33);
        assert_eq!(got.device.as_raw(), 0x44);
        assert_eq!(got.graphics_queue.as_raw(), 0x55);
        assert_eq!(got.queue_family_index, 2);
        let got_v2 = unsafe { (v2.v1.instance)() };
        assert_eq!(got_v2.device.as_raw(), 0x44);

        // ConfigureEvent round-trips cleanly.
        let ev_cfg = EventConfig {
            render_pass_precondition: vulkan::ENSURE_INSIDE,
            graphics_queue_access: 0,
            flags: 1,
        };
        unsafe { (v1.configure_event)(100, &ev_cfg) };
        assert_eq!(vulkan::event_config(100), ev_cfg);

        // Outside recording scope, CommandRecordingState & AccessTexture return false.
        let mut state = UnityVulkanRecordingState::default();
        assert!(!unsafe { (v1.command_recording_state)(&mut state, 0) });
        assert_eq!(state.sub_pass_index, -1);

        // Register a Vulkan texture and buffer.
        let tex_ptr = 0xDEAD_0001usize;
        let tex_id = 77u32;
        let vk_img = vk::Image::from_raw(0x9001);
        vulkan::register_texture(
            tex_ptr,
            tex_id,
            RegisteredVulkanImage {
                image: vk_img,
                resting_layout: vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL,
                aspect: vk::ImageAspectFlags::COLOR,
                usage: vk::ImageUsageFlags::SAMPLED | vk::ImageUsageFlags::TRANSFER_DST,
                format: vk::Format::R8G8B8A8_SRGB,
                extent: vk::Extent3D {
                    width: 256,
                    height: 128,
                    depth: 1,
                },
                image_type: vk::ImageType::TYPE_2D,
                samples: vk::SampleCountFlags::TYPE_1,
                layers: 1,
                mip_count: 2,
            },
        );
        let buf_ptr = 0xDEAD_0002usize;
        let vk_buf = vk::Buffer::from_raw(0xB001);
        vulkan::register_buffer(
            buf_ptr,
            RegisteredVulkanBuffer {
                buffer: vk_buf,
                size_in_bytes: 4096,
                usage: vk::BufferUsageFlags::STORAGE_BUFFER,
            },
        );

        // Enter active recording scope inside a render pass.
        vulkan::begin_recording_scope(RecordingScopeConfig {
            command_buffer: vk::CommandBuffer::from_raw(0xCB01),
            command_buffer_level: vk::CommandBufferLevel::SECONDARY,
            render_pass: vk::RenderPass::from_raw(0xAA01),
            framebuffer: vk::Framebuffer::from_raw(0xFB01),
            inside_render_pass: true,
            current_frame_number: 12,
            safe_frame_number: 10,
        });

        assert!(unsafe { (v1.command_recording_state)(&mut state, 0) });
        assert_eq!(state.command_buffer.as_raw(), 0xCB01);
        assert_eq!(state.render_pass.as_raw(), 0xAA01);
        assert_eq!(state.framebuffer.as_raw(), 0xFB01);
        assert_eq!(state.sub_pass_index, 0);
        assert_eq!(state.current_frame_number, 12);
        assert_eq!(state.safe_frame_number, 10);

        // EnsureOutsideRenderPass clears render_pass & framebuffer; EnsureInsideRenderPass restores them.
        unsafe { (v1.ensure_outside_render_pass)() };
        assert!(unsafe { (v1.command_recording_state)(&mut state, 0) });
        assert_eq!(state.render_pass, vk::RenderPass::null());
        assert_eq!(state.framebuffer, vk::Framebuffer::null());

        unsafe { (v1.ensure_inside_render_pass)() };
        assert!(unsafe { (v1.command_recording_state)(&mut state, 0) });
        assert_eq!(state.render_pass.as_raw(), 0xAA01);
        assert_eq!(state.framebuffer.as_raw(), 0xFB01);

        // AccessTexture with OBSERVE_ONLY returns image metadata without layout transition.
        let mut out_img = UnityVulkanImage::default();
        assert!(unsafe {
            (v1.access_texture)(
                tex_ptr as *mut c_void,
                std::ptr::null(),
                vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                vk::PipelineStageFlags::TRANSFER,
                vk::AccessFlags::TRANSFER_WRITE,
                OBSERVE_ONLY,
                &mut out_img,
            )
        });
        assert_eq!(out_img.image, vk_img);
        assert_eq!(out_img.extent.width, 256);
        assert_eq!(out_img.extent.height, 128);
        assert_eq!(out_img.format, vk::Format::R8G8B8A8_SRGB);

        // Out-of-bounds subresource fails cleanly.
        let bad_sub = vk::ImageSubresource {
            aspect_mask: vk::ImageAspectFlags::COLOR,
            mip_level: 5,
            array_layer: 0,
        };
        assert!(!unsafe {
            (v1.access_texture)(
                tex_ptr as *mut c_void,
                &bad_sub,
                vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                vk::PipelineStageFlags::TRANSFER,
                vk::AccessFlags::TRANSFER_WRITE,
                PIPELINE_BARRIER,
                &mut out_img,
            )
        });

        // AccessTextureByID with PIPELINE_BARRIER records transition for mip 0, and RECREATE is rejected.
        let mip0 = vk::ImageSubresource {
            aspect_mask: vk::ImageAspectFlags::COLOR,
            mip_level: 0,
            array_layer: 0,
        };
        assert!(unsafe {
            (v1.access_texture_by_id)(
                tex_id,
                &mip0,
                vk::ImageLayout::TRANSFER_DST_OPTIMAL,
                vk::PipelineStageFlags::TRANSFER,
                vk::AccessFlags::TRANSFER_WRITE,
                PIPELINE_BARRIER,
                &mut out_img,
            )
        });
        assert!(!unsafe {
            (v1.access_texture)(
                tex_ptr as *mut c_void,
                std::ptr::null(),
                vk::ImageLayout::GENERAL,
                vk::PipelineStageFlags::ALL_COMMANDS,
                vk::AccessFlags::MEMORY_WRITE,
                RECREATE,
                &mut out_img,
            )
        });

        // AccessBuffer succeeds for registered buffer.
        let mut out_buf = UnityVulkanBuffer::default();
        assert!(unsafe {
            (v1.access_buffer)(
                buf_ptr as *mut c_void,
                vk::PipelineStageFlags::COMPUTE_SHADER,
                vk::AccessFlags::SHADER_WRITE,
                PIPELINE_BARRIER,
                &mut out_buf,
            )
        });
        assert_eq!(out_buf.buffer, vk_buf);
        assert_eq!(out_buf.size_in_bytes, 4096);

        // Ending scope restores modified subresource back to resting layout.
        let finished = vulkan::end_recording_scope().expect("active scope");
        assert_eq!(finished.accessed_images, vec![vk_img]);
        assert_eq!(finished.accessed_buffers, vec![vk_buf]);
        assert!(finished.pass_transitions >= 2);
        assert_eq!(finished.transitions.len(), 2);
        assert_eq!(
            finished.transitions[0].old_layout,
            vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL
        );
        assert_eq!(
            finished.transitions[0].new_layout,
            vk::ImageLayout::TRANSFER_DST_OPTIMAL
        );
        assert_eq!(
            finished.transitions[1].old_layout,
            vk::ImageLayout::TRANSFER_DST_OPTIMAL
        );
        assert_eq!(
            finished.transitions[1].new_layout,
            vk::ImageLayout::SHADER_READ_ONLY_OPTIMAL
        );

        vulkan::unregister_texture(tex_ptr, tex_id);
        vulkan::unregister_buffer(buf_ptr);
    }
}
