//! Static iOS rendering plugin registry (`UnityRegisterRenderingPluginV5`,
//! `UnityRegisterRenderingPlugin`), `IUnityInterfaces` / `IUnityGraphics` / `IUnityLog` wiring,
//! and render-event dispatch.
use std::collections::VecDeque;
use std::ffi::c_void;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Mutex, OnceLock};
use unbound_plugin_api::{IUnityInterfaces, RENDERER_METAL, device_event};

pub type UnityPluginLoadFn = unsafe extern "C" fn(*const IUnityInterfaces);
pub type UnityPluginUnloadFn = unsafe extern "C" fn();
pub type UnityRenderingEvent = unsafe extern "C" fn(i32);
pub type UnityRenderingEventAndData = unsafe extern "C" fn(i32, *mut c_void);

#[derive(Clone, Copy)]
struct RegisteredPlugin {
    load: Option<UnityPluginLoadFn>,
    unload: Option<UnityPluginUnloadFn>,
    loaded: bool,
}

#[derive(Default)]
struct PluginRegistryState {
    plugins: Vec<RegisteredPlugin>,
    device_initialized: bool,
}

enum QueuedRenderEvent {
    Simple(UnityRenderingEvent, i32),
    WithData(UnityRenderingEventAndData, i32, usize),
}

static REGISTRY: OnceLock<Mutex<PluginRegistryState>> = OnceLock::new();
static RENDER_EVENTS: OnceLock<Mutex<VecDeque<QueuedRenderEvent>>> = OnceLock::new();
static QUEUED_RENDER_EVENT_COUNT: AtomicUsize = AtomicUsize::new(0);

fn registry() -> &'static Mutex<PluginRegistryState> {
    REGISTRY.get_or_init(|| Mutex::new(PluginRegistryState::default()))
}

fn render_events() -> &'static Mutex<VecDeque<QueuedRenderEvent>> {
    RENDER_EVENTS.get_or_init(|| Mutex::new(VecDeque::new()))
}

extern "C" fn ios_plugin_log_sink(log_type: i32, utf8: *const u8, len: i32) {
    if utf8.is_null() || len <= 0 {
        return;
    }
    let slice = unsafe { std::slice::from_raw_parts(utf8, len as usize) };
    let msg = String::from_utf8_lossy(slice);
    if log_type == 0 || log_type == 4 {
        crate::ios_log_error(&format!("[IUnityLog] {msg}"));
    } else {
        crate::ios_log_info(&format!("[IUnityLog] {msg}"));
    }
}

/// Configures the shared `unbound_plugin_api` registry for iOS Metal (`kUnityGfxRendererMetal`).
pub fn init_graphics_interface() {
    unbound_plugin_api::set_renderer(RENDERER_METAL);
    unbound_plugin_api::set_log_sink(Some(ios_plugin_log_sink));
}

/// Registers a statically linked iOS rendering plugin (`UnityRegisterRenderingPluginV5` /
/// `UnityRegisterRenderingPlugin`).
///
/// Safe to call before Metal initialization (e.g. from Objective-C `+load` or C++ static
/// constructors) or after Metal is already initialized.
pub fn register_rendering_plugin_v5(
    load: Option<UnityPluginLoadFn>,
    unload: Option<UnityPluginUnloadFn>,
) {
    if load.is_none() && unload.is_none() {
        return;
    }
    let load_addr = load.map_or(0usize, |f| f as usize);
    let unload_addr = unload.map_or(0usize, |f| f as usize);

    let invoke_now = {
        let mut state = registry()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        let duplicate = state.plugins.iter().any(|p| {
            p.load.map_or(0, |f| f as usize) == load_addr
                && p.unload.map_or(0, |f| f as usize) == unload_addr
        });
        if duplicate {
            false
        } else {
            let already_init = state.device_initialized;
            state.plugins.push(RegisteredPlugin {
                load,
                unload,
                loaded: already_init,
            });
            already_init
        }
    };

    crate::ios_log_info(&format!(
        "UnityRegisterRenderingPluginV5 registered (load=0x{load_addr:x}, unload=0x{unload_addr:x}, immediate={invoke_now})"
    ));

    if invoke_now {
        if let Some(load_fn) = load {
            unsafe { load_fn(unbound_plugin_api::interfaces()) };
        }
        unbound_plugin_api::send_device_event(device_event::INITIALIZE);
    }
}

/// Calls `UnityPluginLoad(IUnityInterfaces*)` for every statically registered plugin that has not
/// yet been loaded, then dispatches `kUnityGfxDeviceEventInitialize`.
pub fn notify_device_initialized() {
    let pending_loads: Vec<UnityPluginLoadFn> = {
        let mut state = registry()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        state.device_initialized = true;
        let mut to_call = Vec::new();
        for plugin in &mut state.plugins {
            if !plugin.loaded {
                plugin.loaded = true;
                if let Some(load_fn) = plugin.load {
                    to_call.push(load_fn);
                }
            }
        }
        to_call
    };

    let interfaces = unbound_plugin_api::interfaces();
    for load_fn in pending_loads {
        unsafe { load_fn(interfaces) };
    }
    unbound_plugin_api::send_device_event(device_event::INITIALIZE);
}

/// Dispatches `kUnityGfxDeviceEventBeforeReset` to all registered plugin device callbacks.
pub fn notify_before_reset() {
    unbound_plugin_api::send_device_event(device_event::BEFORE_RESET);
}

/// Dispatches `kUnityGfxDeviceEventAfterReset` to all registered plugin device callbacks.
pub fn notify_after_reset() {
    unbound_plugin_api::send_device_event(device_event::AFTER_RESET);
}

/// Dispatches `kUnityGfxDeviceEventShutdown` and invokes each registered plugin's `unload` callback.
pub fn shutdown_plugins() {
    unbound_plugin_api::send_device_event(device_event::SHUTDOWN);
    let unloads: Vec<UnityPluginUnloadFn> = {
        let mut state = registry()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        state.device_initialized = false;
        let mut list = Vec::new();
        for plugin in &mut state.plugins {
            if plugin.loaded {
                plugin.loaded = false;
                if let Some(unload_fn) = plugin.unload {
                    list.push(unload_fn);
                }
            }
        }
        list
    };
    for unload_fn in unloads {
        unsafe { unload_fn() };
    }
}

/// Queues a `GL.IssuePluginEvent` callback to run inside the next Metal frame scope.
pub fn issue_plugin_event(callback: Option<UnityRenderingEvent>, event_id: i32) {
    if let Some(cb) = callback {
        let mut queue = render_events()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        queue.push_back(QueuedRenderEvent::Simple(cb, event_id));
        QUEUED_RENDER_EVENT_COUNT.store(queue.len(), Ordering::Release);
    }
}

/// Queues a `CommandBuffer.IssuePluginEventAndData` callback to run inside the next Metal frame.
pub fn issue_plugin_event_and_data(
    callback: Option<UnityRenderingEventAndData>,
    event_id: i32,
    data: *mut c_void,
) {
    if let Some(cb) = callback {
        let mut queue = render_events()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        queue.push_back(QueuedRenderEvent::WithData(cb, event_id, data as usize));
        QUEUED_RENDER_EVENT_COUNT.store(queue.len(), Ordering::Release);
    }
}

/// Lock-free check whether any native plugin render callbacks are waiting for the current frame.
pub fn has_queued_render_events() -> bool {
    QUEUED_RENDER_EVENT_COUNT.load(Ordering::Acquire) > 0
}

/// Executes all queued render events in FIFO order. Returns how many ran.
pub fn execute_queued_render_events() -> usize {
    if !has_queued_render_events() {
        return 0;
    }
    let events: Vec<QueuedRenderEvent> = {
        let mut queue = render_events()
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        let drained = queue.drain(..).collect();
        QUEUED_RENDER_EVENT_COUNT.store(0, Ordering::Release);
        drained
    };
    let count = events.len();
    for ev in events {
        match ev {
            QueuedRenderEvent::Simple(cb, id) => unsafe { cb(id) },
            QueuedRenderEvent::WithData(cb, id, data) => unsafe { cb(id, data as *mut c_void) },
        }
    }
    count
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicI32, AtomicUsize, Ordering};
    use unbound_plugin_api::{IUnityGraphics, guid};

    static LOAD_COUNT: AtomicUsize = AtomicUsize::new(0);
    static UNLOAD_COUNT: AtomicUsize = AtomicUsize::new(0);
    static DEVICE_EVENTS: AtomicUsize = AtomicUsize::new(0);
    static SEEN_RENDERER: AtomicI32 = AtomicI32::new(-1);
    static RENDER_EVENT_SUM: AtomicI32 = AtomicI32::new(0);

    extern "C" fn test_device_event(event_type: i32) {
        if event_type == device_event::INITIALIZE {
            DEVICE_EVENTS.fetch_add(1, Ordering::SeqCst);
        }
    }

    unsafe extern "C" fn test_plugin_load(interfaces: *const IUnityInterfaces) {
        LOAD_COUNT.fetch_add(1, Ordering::SeqCst);
        let iface = unsafe { &*interfaces };
        let gfx = (iface.get_interface_split)(guid::GRAPHICS.high, guid::GRAPHICS.low)
            as *const IUnityGraphics;
        assert!(!gfx.is_null());
        let gfx = unsafe { &*gfx };
        SEEN_RENDERER.store((gfx.get_renderer)(), Ordering::SeqCst);
        (gfx.register_device_event_callback)(Some(test_device_event));
    }

    unsafe extern "C" fn test_plugin_unload() {
        UNLOAD_COUNT.fetch_add(1, Ordering::SeqCst);
    }

    unsafe extern "C" fn test_render_event(event_id: i32) {
        RENDER_EVENT_SUM.fetch_add(event_id, Ordering::SeqCst);
    }

    #[test]
    fn static_plugin_registers_loads_receives_metal_renderer_and_unloads() {
        init_graphics_interface();
        register_rendering_plugin_v5(Some(test_plugin_load), Some(test_plugin_unload));
        // Duplicate registration is ignored.
        register_rendering_plugin_v5(Some(test_plugin_load), Some(test_plugin_unload));

        notify_device_initialized();
        assert_eq!(LOAD_COUNT.load(Ordering::SeqCst), 1);
        assert_eq!(SEEN_RENDERER.load(Ordering::SeqCst), RENDERER_METAL);
        assert!(DEVICE_EVENTS.load(Ordering::SeqCst) >= 1);

        issue_plugin_event(Some(test_render_event), 17);
        issue_plugin_event(Some(test_render_event), 25);
        assert_eq!(execute_queued_render_events(), 2);
        assert_eq!(RENDER_EVENT_SUM.load(Ordering::SeqCst), 42);

        shutdown_plugins();
        assert_eq!(UNLOAD_COUNT.load(Ordering::SeqCst), 1);
    }
}
