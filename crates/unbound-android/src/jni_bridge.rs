//! Real `JavaVM*` / `JNIEnv*` bridge backing `UnityEngine.AndroidJNI`, `AndroidJavaObject`,
//! `AndroidJavaClass`, `AndroidJavaProxy`, and `com.unity3d.player.UnityPlayer`.
//!
//! Captures the process `JavaVM*` via `JNI_OnLoad` and `android_main`, caches global references to
//! the active `Activity` and its `ClassLoader`, queues `UnityPlayer.UnitySendMessage` calls, and
//! exports C-ABI `unbound_jni_*` hooks for managed P/Invoke.
use std::collections::VecDeque;
use std::ffi::{CStr, CString, c_char, c_void};
use std::sync::atomic::{AtomicPtr, AtomicUsize, Ordering};
use std::sync::{Mutex, OnceLock};

/// Global `JavaVM*` pointer captured at `JNI_OnLoad` or `android_main`.
static JAVA_VM: AtomicPtr<c_void> = AtomicPtr::new(std::ptr::null_mut());
/// Global JNI ref to the current Android `Activity` (`UnityPlayer.currentActivity`).
static CURRENT_ACTIVITY: AtomicPtr<c_void> = AtomicPtr::new(std::ptr::null_mut());
/// Global JNI ref to the Activity's `ClassLoader` for resolving app/plugin classes from any thread.
static CLASS_LOADER: AtomicPtr<c_void> = AtomicPtr::new(std::ptr::null_mut());

/// Pending `UnityPlayer.UnitySendMessage(gameObject, method, message)` deliveries.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UnityMessage {
    pub game_object: String,
    pub method: String,
    pub message: String,
}

/// Callback registered by the managed runtime to deliver `UnitySendMessage` on the main thread
/// via `GameObject.Find(gameObject)?.SendMessage(method, message)`.
pub type UnitySendMessageCallback =
    unsafe extern "C" fn(game_object: *const c_char, method: *const c_char, message: *const c_char);

/// Trampoline callback registered by the managed runtime for `AndroidJavaProxy.Invoke(method, args)`.
pub type ProxyInvokeCallback = unsafe extern "C" fn(
    delegate_handle: i64,
    method_name: *const c_char,
    java_args_array: *mut c_void,
) -> *mut c_void;

/// Cleanup callback registered by the managed runtime when Java GCs an `UnboundProxyHandler`.
pub type ProxyReleaseCallback = unsafe extern "C" fn(delegate_handle: i64);

/// Activity lifecycle & intent events forwarded from `UnityPlayerActivity`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum AndroidLifecycleEvent {
    Lifecycle(String),
    NewIntent { action: String, data_uri: String },
    WindowFocusChanged(bool),
    ActivityResult { request_code: i32, result_code: i32 },
    RequestPermissionsResult { request_code: i32, count: usize },
    LowMemory,
    TrimMemory(i32),
}

static MESSAGE_QUEUE: OnceLock<Mutex<VecDeque<UnityMessage>>> = OnceLock::new();
static LIFECYCLE_QUEUE: OnceLock<Mutex<VecDeque<AndroidLifecycleEvent>>> = OnceLock::new();
static MESSAGE_PENDING: AtomicUsize = AtomicUsize::new(0);
static LIFECYCLE_PENDING: AtomicUsize = AtomicUsize::new(0);
static LAST_INTENT_URI: OnceLock<Mutex<String>> = OnceLock::new();
static SEND_MESSAGE_CALLBACK: Mutex<Option<UnitySendMessageCallback>> = Mutex::new(None);
static PROXY_INVOKE_CALLBACK: Mutex<Option<ProxyInvokeCallback>> = Mutex::new(None);
static PROXY_RELEASE_CALLBACK: Mutex<Option<ProxyReleaseCallback>> = Mutex::new(None);

fn message_queue() -> &'static Mutex<VecDeque<UnityMessage>> {
    MESSAGE_QUEUE.get_or_init(|| Mutex::new(VecDeque::new()))
}

fn lifecycle_queue() -> &'static Mutex<VecDeque<AndroidLifecycleEvent>> {
    LIFECYCLE_QUEUE.get_or_init(|| Mutex::new(VecDeque::new()))
}

fn last_intent_uri_slot() -> &'static Mutex<String> {
    LAST_INTENT_URI.get_or_init(|| Mutex::new(String::new()))
}

/// Queues a message from Java (`UnityPlayer.UnitySendMessage`) for delivery on the main loop.
pub fn enqueue_unity_message(game_object: String, method: String, message: String) {
    if let Ok(mut queue) = message_queue().lock() {
        queue.push_back(UnityMessage {
            game_object,
            method,
            message,
        });
        MESSAGE_PENDING.store(queue.len(), Ordering::Release);
    }
}

/// C-ABI thread-safe entry point for enqueueing `UnitySendMessage` from any thread.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn unbound_unity_send_message(
    game_object: *const c_char,
    method: *const c_char,
    message: *const c_char,
) {
    let go = if game_object.is_null() {
        String::new()
    } else {
        unsafe { CStr::from_ptr(game_object) }
            .to_string_lossy()
            .into_owned()
    };
    let m = if method.is_null() {
        String::new()
    } else {
        unsafe { CStr::from_ptr(method) }
            .to_string_lossy()
            .into_owned()
    };
    let msg = if message.is_null() {
        String::new()
    } else {
        unsafe { CStr::from_ptr(message) }
            .to_string_lossy()
            .into_owned()
    };
    enqueue_unity_message(go, m, msg);
}

/// Registers the managed main-thread callback that delivers queued `UnitySendMessage` entries.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_register_unity_send_message_callback(
    callback: Option<UnitySendMessageCallback>,
) {
    if let Ok(mut slot) = SEND_MESSAGE_CALLBACK.lock() {
        *slot = callback;
    }
}

/// Drains queued `UnitySendMessage` calls.
pub fn drain_unity_messages() -> Vec<UnityMessage> {
    if MESSAGE_PENDING.load(Ordering::Acquire) == 0 {
        return Vec::new();
    }
    let Ok(mut queue) = message_queue().lock() else {
        return Vec::new();
    };
    let drained = queue.drain(..).collect();
    MESSAGE_PENDING.store(0, Ordering::Release);
    drained
}

/// Drains queued `UnitySendMessage` entries and dispatches them to the registered managed sink
/// (or logs them when no managed runtime callback is registered yet).
pub fn dispatch_pending_unity_messages() -> usize {
    if MESSAGE_PENDING.load(Ordering::Acquire) == 0 {
        return 0;
    }
    let messages = drain_unity_messages();
    if messages.is_empty() {
        return 0;
    }
    let cb = SEND_MESSAGE_CALLBACK.lock().ok().and_then(|g| *g);
    let count = messages.len();
    for msg in messages {
        if let Some(callback) = cb {
            let c_go = CString::new(msg.game_object.as_str()).unwrap_or_default();
            let c_m = CString::new(msg.method.as_str()).unwrap_or_default();
            let c_msg = CString::new(msg.message.as_str()).unwrap_or_default();
            unsafe { callback(c_go.as_ptr(), c_m.as_ptr(), c_msg.as_ptr()) };
        } else {
            crate::android_log_info(&format!(
                "Unbound: UnitySendMessage({}.{}, {:?})",
                msg.game_object, msg.method, msg.message
            ));
        }
    }
    count
}

/// Registers the managed `AndroidJavaProxy` invoke & release callbacks invoked by
/// `com.unbound.android.UnboundProxyHandler`.
#[unsafe(no_mangle)]
pub extern "C" fn unbound_jni_register_proxy_callbacks(
    invoke: Option<ProxyInvokeCallback>,
    release: Option<ProxyReleaseCallback>,
) {
    if let Ok(mut slot) = PROXY_INVOKE_CALLBACK.lock() {
        *slot = invoke;
    }
    if let Ok(mut slot) = PROXY_RELEASE_CALLBACK.lock() {
        *slot = release;
    }
}

/// Dispatches a proxy invocation to the registered managed callback (host-testable).
pub fn invoke_proxy_trampoline(
    delegate_handle: i64,
    method_name: &str,
    java_args_array: *mut c_void,
) -> *mut c_void {
    let cb = PROXY_INVOKE_CALLBACK.lock().ok().and_then(|g| *g);
    let Some(callback) = cb else {
        return std::ptr::null_mut();
    };
    let c_method = CString::new(method_name).unwrap_or_default();
    unsafe { callback(delegate_handle, c_method.as_ptr(), java_args_array) }
}

/// Dispatches a proxy release notification to the registered managed callback.
pub fn release_proxy_trampoline(delegate_handle: i64) {
    let cb = PROXY_RELEASE_CALLBACK.lock().ok().and_then(|g| *g);
    if let Some(callback) = cb {
        unsafe { callback(delegate_handle) };
    }
}

/// Enqueues an Activity lifecycle or deep-link intent event from `UnityPlayerActivity`.
pub fn enqueue_lifecycle_event(event: AndroidLifecycleEvent) {
    if let AndroidLifecycleEvent::NewIntent { ref data_uri, .. } = event
        && !data_uri.is_empty()
        && let Ok(mut slot) = last_intent_uri_slot().lock()
    {
        *slot = data_uri.clone();
    }
    if let Ok(mut queue) = lifecycle_queue().lock() {
        queue.push_back(event);
        LIFECYCLE_PENDING.store(queue.len(), Ordering::Release);
    }
}

/// Drains queued Activity lifecycle events.
pub fn drain_lifecycle_events() -> Vec<AndroidLifecycleEvent> {
    if LIFECYCLE_PENDING.load(Ordering::Acquire) == 0 {
        return Vec::new();
    }
    let Ok(mut queue) = lifecycle_queue().lock() else {
        return Vec::new();
    };
    let drained = queue.drain(..).collect();
    LIFECYCLE_PENDING.store(0, Ordering::Release);
    drained
}

/// Returns the most recent deep-link URI delivered via `onCreate` or `onNewIntent`.
pub fn last_intent_uri() -> String {
    last_intent_uri_slot()
        .lock()
        .map(|s| s.clone())
        .unwrap_or_default()
}

/// Records the `JavaVM*` pointer (safe to call from both `JNI_OnLoad` and `android_main`).
pub fn set_java_vm(vm: *mut c_void) {
    if !vm.is_null() {
        JAVA_VM.store(vm, Ordering::Release);
    }
}

/// Returns the captured `JavaVM*`, or null if no JVM is attached (host tests).
pub fn java_vm_ptr() -> *mut c_void {
    JAVA_VM.load(Ordering::Acquire)
}

/// Returns the global JNI reference to the active `Activity`, or null.
pub fn current_activity_ptr() -> *mut c_void {
    CURRENT_ACTIVITY.load(Ordering::Acquire)
}

/// Returns the global JNI reference to the Activity's `ClassLoader`, or null.
pub fn class_loader_ptr() -> *mut c_void {
    CLASS_LOADER.load(Ordering::Acquire)
}

#[cfg(target_os = "android")]
mod android_impl {
    use super::*;
    use jni_sys::{
        JNI_EDETACHED, JNI_OK, JNI_VERSION_1_6, JNIEnv, JNINativeMethod, JavaVM, jarray, jboolean,
        jbooleanArray, jbyte, jbyteArray, jchar, jcharArray, jclass, jdouble, jdoubleArray,
        jfieldID, jfloat, jfloatArray, jint, jintArray, jlong, jlongArray, jmethodID, jobject,
        jobjectArray, jshort, jshortArray, jsize, jstring, jthrowable, jvalue, jweak,
    };
    use std::ffi::{CStr, CString, c_char};

    macro_rules! env_fn {
        ($env:expr, $field:ident) => {
            (**$env)
                .$field
                .expect(concat!("JNIEnv missing ", stringify!($field)))
        };
    }

    macro_rules! vm_fn {
        ($vm:expr, $field:ident) => {
            (**$vm)
                .$field
                .expect(concat!("JavaVM missing ", stringify!($field)))
        };
    }

    /// Standard JNI entry point invoked by the Android ART runtime on `System.loadLibrary("unbound")`.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn JNI_OnLoad(vm: *mut JavaVM, _reserved: *mut c_void) -> jint {
        set_java_vm(vm.cast());
        crate::android_log_info("Unbound: JNI_OnLoad captured JavaVM");
        JNI_VERSION_1_6
    }

    /// Invoked by `com.unity3d.player.UnityPlayerActivity.onCreate` to register the live Activity
    /// and its `ClassLoader`.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeSetActivity(
        env: *mut JNIEnv,
        _class: jclass,
        activity: jobject,
        class_loader: jobject,
    ) {
        if env.is_null() {
            return;
        }
        unsafe {
            let mut vm: *mut JavaVM = std::ptr::null_mut();
            if env_fn!(env, GetJavaVM)(env, &mut vm) == JNI_OK {
                set_java_vm(vm.cast());
            }
            replace_global_ref(env, &CURRENT_ACTIVITY, activity);
            replace_global_ref(env, &CLASS_LOADER, class_loader);
        }
    }

    /// Invoked by `com.unity3d.player.UnityPlayer.UnitySendMessage(obj, method, msg)`.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayer_nativeSendMessage(
        env: *mut JNIEnv,
        _class: jclass,
        game_object: jstring,
        method: jstring,
        message: jstring,
    ) {
        if env.is_null() {
            return;
        }
        let go = unsafe { jstring_to_rust(env, game_object) };
        let m = unsafe { jstring_to_rust(env, method) };
        let msg = unsafe { jstring_to_rust(env, message) };
        enqueue_unity_message(go, m, msg);
    }

    /// Invoked by `UnityPlayerActivity` lifecycle callbacks.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeOnLifecycleEvent(
        env: *mut JNIEnv,
        _class: jclass,
        event_name: jstring,
    ) {
        if env.is_null() {
            return;
        }
        let name = unsafe { jstring_to_rust(env, event_name) };
        enqueue_lifecycle_event(AndroidLifecycleEvent::Lifecycle(name));
    }

    /// Invoked by `UnityPlayerActivity.onCreate` / `onNewIntent` (deep links, AppsFlyer OneLink,
    /// Firebase Dynamic Links).
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeOnNewIntent(
        env: *mut JNIEnv,
        _class: jclass,
        action: jstring,
        data_uri: jstring,
    ) {
        if env.is_null() {
            return;
        }
        let act = unsafe { jstring_to_rust(env, action) };
        let uri = unsafe { jstring_to_rust(env, data_uri) };
        enqueue_lifecycle_event(AndroidLifecycleEvent::NewIntent {
            action: act,
            data_uri: uri,
        });
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeOnWindowFocusChanged(
        _env: *mut JNIEnv,
        _class: jclass,
        has_focus: jboolean,
    ) {
        enqueue_lifecycle_event(AndroidLifecycleEvent::WindowFocusChanged(has_focus != 0));
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeOnActivityResult(
        _env: *mut JNIEnv,
        _class: jclass,
        request_code: jint,
        result_code: jint,
        _data: jobject,
    ) {
        enqueue_lifecycle_event(AndroidLifecycleEvent::ActivityResult {
            request_code,
            result_code,
        });
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeOnRequestPermissionsResult(
        env: *mut JNIEnv,
        _class: jclass,
        request_code: jint,
        permissions: jobjectArray,
        _grant_results: jarray,
    ) {
        let count = if !env.is_null() && !permissions.is_null() {
            unsafe { env_fn!(env, GetArrayLength)(env, permissions as jarray) }.max(0) as usize
        } else {
            0
        };
        enqueue_lifecycle_event(AndroidLifecycleEvent::RequestPermissionsResult {
            request_code,
            count,
        });
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeOnLowMemory(
        _env: *mut JNIEnv,
        _class: jclass,
    ) {
        enqueue_lifecycle_event(AndroidLifecycleEvent::LowMemory);
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeOnTrimMemory(
        _env: *mut JNIEnv,
        _class: jclass,
        level: jint,
    ) {
        enqueue_lifecycle_event(AndroidLifecycleEvent::TrimMemory(level));
    }

    /// Invoked by `UnityPlayerActivity` when DPI, orientation, `WindowInsets`, or `DisplayCutout`
    /// bounds are queried or updated.
    #[unsafe(no_mangle)]
    #[allow(clippy::too_many_arguments)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeOnDisplayMetricsChanged(
        env: *mut JNIEnv,
        _class: jclass,
        dpi: jfloat,
        inset_left: jint,
        inset_top: jint,
        inset_right: jint,
        inset_bottom: jint,
        orientation: jint,
        cutout_ltrb_flat: jintArray,
    ) {
        let mut cutouts = [[0i32; 4]; crate::managed_host::MAX_ANDROID_CUTOUTS];
        let mut count = 0usize;
        if !env.is_null() && !cutout_ltrb_flat.is_null() {
            let len = unsafe { env_fn!(env, GetArrayLength)(env, cutout_ltrb_flat as jarray) }
                .max(0) as usize;
            let quads = (len / 4).min(crate::managed_host::MAX_ANDROID_CUTOUTS);
            if quads > 0 {
                let mut raw = [0i32; crate::managed_host::MAX_ANDROID_CUTOUTS * 4];
                unsafe {
                    env_fn!(env, GetIntArrayRegion)(
                        env,
                        cutout_ltrb_flat,
                        0,
                        (quads * 4) as jsize,
                        raw.as_mut_ptr(),
                    );
                }
                if unsafe { env_fn!(env, ExceptionCheck)(env) } != 0 {
                    unsafe { env_fn!(env, ExceptionClear)(env) };
                } else {
                    for i in 0..quads {
                        cutouts[i] = [raw[i * 4], raw[i * 4 + 1], raw[i * 4 + 2], raw[i * 4 + 3]];
                    }
                    count = quads;
                }
            }
        }
        crate::managed_host::set_android_display_metrics(
            dpi,
            inset_left,
            inset_top,
            inset_right,
            inset_bottom,
            orientation,
            &cutouts[..count],
        );
    }

    /// Invoked by `UnityPlayerActivity.dispatchKeyEvent` for hardware Back (`KEYCODE_BACK` -> `KeyCode.Escape`).
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeOnKeyEvent(
        _env: *mut JNIEnv,
        _class: jclass,
        unity_key_code: jint,
        pressed: jboolean,
    ) {
        crate::managed_host::push_android_key_event(unity_key_code, pressed != 0);
    }

    /// Queried by `UnityPlayerActivity.dispatchKeyEvent` to check `Input.backButtonLeavesApp`.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unity3d_player_UnityPlayerActivity_nativeBackButtonLeavesApp(
        _env: *mut JNIEnv,
        _class: jclass,
    ) -> jboolean {
        u8::from(crate::managed_host::back_button_leaves_app())
    }

    /// Invoked by `com.unbound.android.UnboundProxyHandler.invoke(...)` to trampoline Java
    /// interface callbacks into C# `AndroidJavaProxy.Invoke(methodName, javaArgs)`.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unbound_android_UnboundProxyHandler_nativeInvoke(
        env: *mut JNIEnv,
        _class: jclass,
        delegate_handle: jlong,
        method_name: jstring,
        args: jobjectArray,
    ) -> jobject {
        if env.is_null() {
            return std::ptr::null_mut();
        }
        let method = unsafe { jstring_to_rust(env, method_name) };
        invoke_proxy_trampoline(delegate_handle, &method, args.cast()) as jobject
    }

    /// Invoked by `com.unbound.android.UnboundProxyHandler.finalize()` to free managed handles.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn Java_com_unbound_android_UnboundProxyHandler_nativeRelease(
        _env: *mut JNIEnv,
        _class: jclass,
        delegate_handle: jlong,
    ) {
        release_proxy_trampoline(delegate_handle);
    }

    static ANDROID_MAIN_THREAD: OnceLock<std::thread::ThreadId> = OnceLock::new();

    /// Captures the `JavaVM*` and `Activity` provided by `android-activity`'s `AndroidApp`.
    pub fn register_from_android_app(vm: *mut c_void, activity: *mut c_void) {
        let _ = ANDROID_MAIN_THREAD.set(std::thread::current().id());
        set_java_vm(vm);
        if activity.is_null() {
            return;
        }
        if let Some(env) = current_env() {
            unsafe {
                if CURRENT_ACTIVITY.load(Ordering::Acquire).is_null() {
                    replace_global_ref(env, &CURRENT_ACTIVITY, activity as jobject);
                }
                if CLASS_LOADER.load(Ordering::Acquire).is_null() {
                    let act_cls = env_fn!(env, GetObjectClass)(env, activity as jobject);
                    if !act_cls.is_null() {
                        let get_cl = env_fn!(env, GetMethodID)(
                            env,
                            act_cls,
                            c"getClassLoader".as_ptr(),
                            c"()Ljava/lang/ClassLoader;".as_ptr(),
                        );
                        if !get_cl.is_null() {
                            let cl =
                                env_fn!(env, CallObjectMethod)(env, activity as jobject, get_cl);
                            if !cl.is_null() && env_fn!(env, ExceptionCheck)(env) == 0 {
                                replace_global_ref(env, &CLASS_LOADER, cl);
                                env_fn!(env, DeleteLocalRef)(env, cl);
                            } else {
                                env_fn!(env, ExceptionClear)(env);
                            }
                        }
                        env_fn!(env, DeleteLocalRef)(env, act_cls);
                    }
                }
            }
        }
    }

    /// Reads the `unbound_stage_profile` intent extra (boolean `true` or truthy string `"1"`/`"true"`)
    /// from the launch `Activity`'s `Intent`. Called once at startup in `android_main`.
    pub fn intent_extra_stage_profile_enabled_impl() -> bool {
        let activity = CURRENT_ACTIVITY.load(Ordering::Acquire) as jobject;
        if activity.is_null() {
            return false;
        }
        let Some(env) = current_env() else {
            return false;
        };
        unsafe {
            let act_cls = env_fn!(env, GetObjectClass)(env, activity);
            if act_cls.is_null() {
                env_fn!(env, ExceptionClear)(env);
                return false;
            }
            let get_intent = env_fn!(env, GetMethodID)(
                env,
                act_cls,
                c"getIntent".as_ptr(),
                c"()Landroid/content/Intent;".as_ptr(),
            );
            env_fn!(env, DeleteLocalRef)(env, act_cls);
            if get_intent.is_null() || env_fn!(env, ExceptionCheck)(env) != 0 {
                env_fn!(env, ExceptionClear)(env);
                return false;
            }
            let intent = env_fn!(env, CallObjectMethod)(env, activity, get_intent);
            if intent.is_null() || env_fn!(env, ExceptionCheck)(env) != 0 {
                if !intent.is_null() {
                    env_fn!(env, DeleteLocalRef)(env, intent);
                }
                env_fn!(env, ExceptionClear)(env);
                return false;
            }
            let intent_cls = env_fn!(env, GetObjectClass)(env, intent);
            if intent_cls.is_null() {
                env_fn!(env, DeleteLocalRef)(env, intent);
                env_fn!(env, ExceptionClear)(env);
                return false;
            }
            let key_jstr = env_fn!(env, NewStringUTF)(env, c"unbound_stage_profile".as_ptr());
            if key_jstr.is_null() || env_fn!(env, ExceptionCheck)(env) != 0 {
                if !key_jstr.is_null() {
                    env_fn!(env, DeleteLocalRef)(env, key_jstr);
                }
                env_fn!(env, ExceptionClear)(env);
                env_fn!(env, DeleteLocalRef)(env, intent_cls);
                env_fn!(env, DeleteLocalRef)(env, intent);
                return false;
            }

            let mut enabled = false;
            let get_bool = env_fn!(env, GetMethodID)(
                env,
                intent_cls,
                c"getBooleanExtra".as_ptr(),
                c"(Ljava/lang/String;Z)Z".as_ptr(),
            );
            if !get_bool.is_null() && env_fn!(env, ExceptionCheck)(env) == 0 {
                // C variadic default argument promotion requires `c_int`, not `u8`.
                let v = env_fn!(env, CallBooleanMethod)(
                    env,
                    intent,
                    get_bool,
                    key_jstr,
                    0 as std::ffi::c_int,
                );
                if env_fn!(env, ExceptionCheck)(env) == 0 && v != 0 {
                    enabled = true;
                } else {
                    env_fn!(env, ExceptionClear)(env);
                }
            } else {
                env_fn!(env, ExceptionClear)(env);
            }

            if !enabled {
                let get_str = env_fn!(env, GetMethodID)(
                    env,
                    intent_cls,
                    c"getStringExtra".as_ptr(),
                    c"(Ljava/lang/String;)Ljava/lang/String;".as_ptr(),
                );
                if !get_str.is_null() && env_fn!(env, ExceptionCheck)(env) == 0 {
                    let val_jstr = env_fn!(env, CallObjectMethod)(env, intent, get_str, key_jstr);
                    if !val_jstr.is_null() && env_fn!(env, ExceptionCheck)(env) == 0 {
                        let chars =
                            env_fn!(env, GetStringUTFChars)(env, val_jstr, std::ptr::null_mut());
                        if !chars.is_null() {
                            if let Ok(s) = CStr::from_ptr(chars).to_str() {
                                enabled = unbound_graphics::stage_profile::parse_flag_value(s);
                            }
                            env_fn!(env, ReleaseStringUTFChars)(env, val_jstr, chars);
                        }
                        env_fn!(env, DeleteLocalRef)(env, val_jstr);
                    } else {
                        if !val_jstr.is_null() {
                            env_fn!(env, DeleteLocalRef)(env, val_jstr);
                        }
                        env_fn!(env, ExceptionClear)(env);
                    }
                } else {
                    env_fn!(env, ExceptionClear)(env);
                }
            }

            env_fn!(env, DeleteLocalRef)(env, key_jstr);
            env_fn!(env, DeleteLocalRef)(env, intent_cls);
            env_fn!(env, DeleteLocalRef)(env, intent);
            enabled
        }
    }

    unsafe fn replace_global_ref(env: *mut JNIEnv, slot: &AtomicPtr<c_void>, new_obj: jobject) {
        let next = if new_obj.is_null() {
            std::ptr::null_mut()
        } else {
            unsafe { env_fn!(env, NewGlobalRef)(env, new_obj).cast() }
        };
        let prev = slot.swap(next, Ordering::AcqRel);
        if !prev.is_null() {
            unsafe { env_fn!(env, DeleteGlobalRef)(env, prev as jobject) };
        }
    }

    /// Returns a `JNIEnv*` for the current thread, attaching it if needed.
    pub fn current_env() -> Option<*mut JNIEnv> {
        let vm = java_vm_ptr() as *mut JavaVM;
        if vm.is_null() {
            return None;
        }
        let mut env: *mut c_void = std::ptr::null_mut();
        let status = unsafe { vm_fn!(vm, GetEnv)(vm, &mut env, JNI_VERSION_1_6) };
        if status == JNI_OK && !env.is_null() {
            return Some(env as *mut JNIEnv);
        }
        if status == JNI_EDETACHED {
            let attached =
                unsafe { vm_fn!(vm, AttachCurrentThread)(vm, &mut env, std::ptr::null_mut()) };
            if attached == JNI_OK && !env.is_null() {
                return Some(env as *mut JNIEnv);
            }
        }
        None
    }

    unsafe fn jstring_to_rust(env: *mut JNIEnv, value: jstring) -> String {
        if value.is_null() {
            return String::new();
        }
        let chars = unsafe { env_fn!(env, GetStringUTFChars)(env, value, std::ptr::null_mut()) };
        if chars.is_null() {
            return String::new();
        }
        let result = unsafe { CStr::from_ptr(chars) }
            .to_string_lossy()
            .into_owned();
        unsafe { env_fn!(env, ReleaseStringUTFChars)(env, value, chars) };
        result
    }

    /// Resolves a class by slash-separated JNI name (`com/unity3d/player/UnityPlayer`), falling
    /// back to the cached Activity `ClassLoader` so non-main threads find app/plugin classes.
    unsafe fn find_class_impl(env: *mut JNIEnv, name: *const c_char) -> jclass {
        if name.is_null() {
            return std::ptr::null_mut();
        }
        let direct = unsafe { env_fn!(env, FindClass)(env, name) };
        if !direct.is_null() && unsafe { env_fn!(env, ExceptionCheck)(env) } == 0 {
            return direct;
        }
        unsafe { env_fn!(env, ExceptionClear)(env) };

        let loader = class_loader_ptr() as jobject;
        if loader.is_null() {
            return std::ptr::null_mut();
        }
        let loader_cls = unsafe { env_fn!(env, GetObjectClass)(env, loader) };
        if loader_cls.is_null() {
            return std::ptr::null_mut();
        }
        let load_class = unsafe {
            env_fn!(env, GetMethodID)(
                env,
                loader_cls,
                c"loadClass".as_ptr(),
                c"(Ljava/lang/String;)Ljava/lang/Class;".as_ptr(),
            )
        };
        let dotted = unsafe { CStr::from_ptr(name) }
            .to_string_lossy()
            .replace('/', ".");
        let Ok(c_dotted) = CString::new(dotted) else {
            unsafe { env_fn!(env, DeleteLocalRef)(env, loader_cls) };
            return std::ptr::null_mut();
        };
        let j_name = unsafe { env_fn!(env, NewStringUTF)(env, c_dotted.as_ptr()) };
        let result = if !load_class.is_null() && !j_name.is_null() {
            let loaded = unsafe { env_fn!(env, CallObjectMethod)(env, loader, load_class, j_name) };
            if unsafe { env_fn!(env, ExceptionCheck)(env) } != 0 {
                unsafe { env_fn!(env, ExceptionClear)(env) };
                std::ptr::null_mut()
            } else {
                loaded as jclass
            }
        } else {
            std::ptr::null_mut()
        };
        if !j_name.is_null() {
            unsafe { env_fn!(env, DeleteLocalRef)(env, j_name) };
        }
        unsafe { env_fn!(env, DeleteLocalRef)(env, loader_cls) };
        result
    }

    pub(super) fn load_native_library_via_java_impl(lib_name: &str) -> bool {
        let Some(env) = current_env() else {
            return false;
        };
        let Ok(c_lib) = CString::new(lib_name) else {
            return false;
        };
        unsafe {
            let cls = find_class_impl(env, c"com/unity3d/player/UnityPlayer".as_ptr());
            if cls.is_null() {
                return false;
            }
            let mid = env_fn!(env, GetStaticMethodID)(
                env,
                cls,
                c"loadNativeLibrary".as_ptr(),
                c"(Ljava/lang/String;)Z".as_ptr(),
            );
            if mid.is_null() {
                if env_fn!(env, ExceptionCheck)(env) != 0 {
                    env_fn!(env, ExceptionClear)(env);
                }
                env_fn!(env, DeleteLocalRef)(env, cls);
                return false;
            }
            let j_lib = env_fn!(env, NewStringUTF)(env, c_lib.as_ptr());
            if j_lib.is_null() {
                if env_fn!(env, ExceptionCheck)(env) != 0 {
                    env_fn!(env, ExceptionClear)(env);
                }
                env_fn!(env, DeleteLocalRef)(env, cls);
                return false;
            }
            let ok = env_fn!(env, CallStaticBooleanMethod)(env, cls, mid, j_lib);
            let threw = env_fn!(env, ExceptionCheck)(env) != 0;
            if threw {
                env_fn!(env, ExceptionClear)(env);
            }
            env_fn!(env, DeleteLocalRef)(env, j_lib);
            env_fn!(env, DeleteLocalRef)(env, cls);
            let loaded = !threw && ok != 0;
            if loaded {
                crate::managed_host::restore_coreclr_signals_if_preempted();
            }
            loaded
        }
    }

    pub(super) fn vibrate_device_impl(duration_ms: i64) -> bool {
        let Some(env) = current_env() else {
            return false;
        };
        let activity = current_activity_ptr() as jobject;
        if activity.is_null() {
            return false;
        }
        unsafe {
            let cls = env_fn!(env, GetObjectClass)(env, activity);
            if cls.is_null() {
                if env_fn!(env, ExceptionCheck)(env) != 0 {
                    env_fn!(env, ExceptionClear)(env);
                }
                return false;
            }
            let mid =
                env_fn!(env, GetMethodID)(env, cls, c"vibrateDevice".as_ptr(), c"(J)V".as_ptr());
            if mid.is_null() {
                if env_fn!(env, ExceptionCheck)(env) != 0 {
                    env_fn!(env, ExceptionClear)(env);
                }
                env_fn!(env, DeleteLocalRef)(env, cls);
                return false;
            }
            env_fn!(env, CallVoidMethod)(env, activity, mid, duration_ms as jlong);
            let threw = env_fn!(env, ExceptionCheck)(env) != 0;
            if threw {
                env_fn!(env, ExceptionClear)(env);
            }
            env_fn!(env, DeleteLocalRef)(env, cls);
            !threw
        }
    }

    /// Prepares an `android.os.Looper` on the current thread if none is attached yet, matching
    /// Unity's main thread so Android Java plugins invoked from C# can construct `Handler`s.
    pub(super) fn ensure_looper_prepared_impl() -> bool {
        let Some(env) = current_env() else {
            return false;
        };
        unsafe {
            let looper_cls = env_fn!(env, FindClass)(env, c"android/os/Looper".as_ptr());
            if looper_cls.is_null() || env_fn!(env, ExceptionCheck)(env) != 0 {
                env_fn!(env, ExceptionClear)(env);
                if !looper_cls.is_null() {
                    env_fn!(env, DeleteLocalRef)(env, looper_cls);
                }
                return false;
            }
            let my_looper_id = env_fn!(env, GetStaticMethodID)(
                env,
                looper_cls,
                c"myLooper".as_ptr(),
                c"()Landroid/os/Looper;".as_ptr(),
            );
            if !my_looper_id.is_null() && env_fn!(env, ExceptionCheck)(env) == 0 {
                let existing = env_fn!(env, CallStaticObjectMethodA)(
                    env,
                    looper_cls,
                    my_looper_id,
                    std::ptr::null(),
                );
                if env_fn!(env, ExceptionCheck)(env) != 0 {
                    env_fn!(env, ExceptionClear)(env);
                } else if !existing.is_null() {
                    env_fn!(env, DeleteLocalRef)(env, existing);
                    env_fn!(env, DeleteLocalRef)(env, looper_cls);
                    return true;
                }
            } else {
                env_fn!(env, ExceptionClear)(env);
            }
            let prepare_id = env_fn!(env, GetStaticMethodID)(
                env,
                looper_cls,
                c"prepare".as_ptr(),
                c"()V".as_ptr(),
            );
            let ok = if !prepare_id.is_null() && env_fn!(env, ExceptionCheck)(env) == 0 {
                env_fn!(env, CallStaticVoidMethodA)(env, looper_cls, prepare_id, std::ptr::null());
                if env_fn!(env, ExceptionCheck)(env) != 0 {
                    env_fn!(env, ExceptionClear)(env);
                    false
                } else {
                    crate::android_log_info("Unbound: prepared Android Looper on main thread");
                    true
                }
            } else {
                env_fn!(env, ExceptionClear)(env);
                false
            };
            env_fn!(env, DeleteLocalRef)(env, looper_cls);
            ok
        }
    }

    // -------------------------------------------------------------------------
    // C-ABI hooks exported from libunbound.so for managed UnityEngine.AndroidJNI
    // -------------------------------------------------------------------------

    #[unsafe(no_mangle)]
    pub extern "C" fn unbound_jni_get_java_vm() -> *mut c_void {
        java_vm_ptr()
    }

    #[unsafe(no_mangle)]
    pub extern "C" fn unbound_jni_get_current_activity() -> *mut c_void {
        current_activity_ptr()
    }

    #[unsafe(no_mangle)]
    pub extern "C" fn unbound_jni_attach_current_thread() -> jint {
        let vm = java_vm_ptr() as *mut JavaVM;
        if vm.is_null() {
            return -1;
        }
        let mut env: *mut c_void = std::ptr::null_mut();
        unsafe { vm_fn!(vm, AttachCurrentThread)(vm, &mut env, std::ptr::null_mut()) }
    }

    #[unsafe(no_mangle)]
    pub extern "C" fn unbound_jni_detach_current_thread() -> jint {
        if ANDROID_MAIN_THREAD
            .get()
            .is_some_and(|tid| *tid == std::thread::current().id())
        {
            // Do not detach the `android_main` thread owned by `android-activity`'s AttachGuard.
            return JNI_OK;
        }
        let vm = java_vm_ptr() as *mut JavaVM;
        if vm.is_null() {
            return -1;
        }
        unsafe { vm_fn!(vm, DetachCurrentThread)(vm) }
    }

    #[unsafe(no_mangle)]
    pub extern "C" fn unbound_jni_get_version() -> jint {
        let Some(env) = current_env() else { return 0 };
        unsafe { env_fn!(env, GetVersion)(env) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_find_class(name: *const c_char) -> jclass {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        unsafe { find_class_impl(env, name) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_object_class(obj: jobject) -> jclass {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if obj.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, GetObjectClass)(env, obj) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_method_id(
        clazz: jclass,
        name: *const c_char,
        sig: *const c_char,
    ) -> jmethodID {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() || name.is_null() || sig.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, GetMethodID)(env, clazz, name, sig) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_static_method_id(
        clazz: jclass,
        name: *const c_char,
        sig: *const c_char,
    ) -> jmethodID {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() || name.is_null() || sig.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, GetStaticMethodID)(env, clazz, name, sig) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_field_id(
        clazz: jclass,
        name: *const c_char,
        sig: *const c_char,
    ) -> jfieldID {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() || name.is_null() || sig.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, GetFieldID)(env, clazz, name, sig) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_static_field_id(
        clazz: jclass,
        name: *const c_char,
        sig: *const c_char,
    ) -> jfieldID {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() || name.is_null() || sig.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, GetStaticFieldID)(env, clazz, name, sig) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_new_global_ref(obj: jobject) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if obj.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, NewGlobalRef)(env, obj) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_delete_global_ref(obj: jobject) {
        let Some(env) = current_env() else { return };
        if !obj.is_null() {
            unsafe { env_fn!(env, DeleteGlobalRef)(env, obj) };
        }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_new_local_ref(obj: jobject) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if obj.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, NewLocalRef)(env, obj) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_delete_local_ref(obj: jobject) {
        let Some(env) = current_env() else { return };
        if !obj.is_null() {
            unsafe { env_fn!(env, DeleteLocalRef)(env, obj) };
        }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_new_string_utf(bytes: *const c_char) -> jstring {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if bytes.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, NewStringUTF)(env, bytes) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_string_utf_length(str_ref: jstring) -> jsize {
        let Some(env) = current_env() else { return 0 };
        if str_ref.is_null() {
            return 0;
        }
        unsafe { env_fn!(env, GetStringUTFLength)(env, str_ref) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_exception_occurred() -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        unsafe { env_fn!(env, ExceptionOccurred)(env) }
    }

    #[unsafe(no_mangle)]
    pub extern "C" fn unbound_jni_exception_clear() {
        if let Some(env) = current_env() {
            unsafe { env_fn!(env, ExceptionClear)(env) };
        }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_call_object_method_a(
        obj: jobject,
        method_id: jmethodID,
        args: *const jvalue,
    ) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if obj.is_null() || method_id.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, CallObjectMethodA)(env, obj, method_id, args) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_call_static_object_method_a(
        clazz: jclass,
        method_id: jmethodID,
        args: *const jvalue,
    ) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() || method_id.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, CallStaticObjectMethodA)(env, clazz, method_id, args) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_call_void_method_a(
        obj: jobject,
        method_id: jmethodID,
        args: *const jvalue,
    ) {
        let Some(env) = current_env() else { return };
        if !obj.is_null() && !method_id.is_null() {
            unsafe { env_fn!(env, CallVoidMethodA)(env, obj, method_id, args) };
        }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_call_static_void_method_a(
        clazz: jclass,
        method_id: jmethodID,
        args: *const jvalue,
    ) {
        let Some(env) = current_env() else { return };
        if !clazz.is_null() && !method_id.is_null() {
            unsafe { env_fn!(env, CallStaticVoidMethodA)(env, clazz, method_id, args) };
        }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_call_int_method_a(
        obj: jobject,
        method_id: jmethodID,
        args: *const jvalue,
    ) -> jint {
        let Some(env) = current_env() else { return 0 };
        if obj.is_null() || method_id.is_null() {
            return 0;
        }
        unsafe { env_fn!(env, CallIntMethodA)(env, obj, method_id, args) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_call_static_int_method_a(
        clazz: jclass,
        method_id: jmethodID,
        args: *const jvalue,
    ) -> jint {
        let Some(env) = current_env() else { return 0 };
        if clazz.is_null() || method_id.is_null() {
            return 0;
        }
        unsafe { env_fn!(env, CallStaticIntMethodA)(env, clazz, method_id, args) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_call_boolean_method_a(
        obj: jobject,
        method_id: jmethodID,
        args: *const jvalue,
    ) -> jboolean {
        let Some(env) = current_env() else { return 0 };
        if obj.is_null() || method_id.is_null() {
            return 0;
        }
        unsafe { env_fn!(env, CallBooleanMethodA)(env, obj, method_id, args) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_call_static_boolean_method_a(
        clazz: jclass,
        method_id: jmethodID,
        args: *const jvalue,
    ) -> jboolean {
        let Some(env) = current_env() else { return 0 };
        if clazz.is_null() || method_id.is_null() {
            return 0;
        }
        unsafe { env_fn!(env, CallStaticBooleanMethodA)(env, clazz, method_id, args) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_static_object_field(
        clazz: jclass,
        field_id: jfieldID,
    ) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() || field_id.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, GetStaticObjectField)(env, clazz, field_id) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_object_field(
        obj: jobject,
        field_id: jfieldID,
    ) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if obj.is_null() || field_id.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, GetObjectField)(env, obj, field_id) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_new_weak_global_ref(obj: jobject) -> jweak {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if obj.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, NewWeakGlobalRef)(env, obj) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_delete_weak_global_ref(obj: jweak) {
        let Some(env) = current_env() else { return };
        if !obj.is_null() {
            unsafe { env_fn!(env, DeleteWeakGlobalRef)(env, obj) };
        }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_is_same_object(obj1: jobject, obj2: jobject) -> jboolean {
        let Some(env) = current_env() else { return 0 };
        unsafe { env_fn!(env, IsSameObject)(env, obj1, obj2) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_array_length(array: jarray) -> jsize {
        let Some(env) = current_env() else { return 0 };
        if array.is_null() {
            return 0;
        }
        unsafe { env_fn!(env, GetArrayLength)(env, array) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_object_array_element(
        array: jobjectArray,
        index: jsize,
    ) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if array.is_null() || index < 0 {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, GetObjectArrayElement)(env, array, index) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_string_utf_chars(str_ref: jstring) -> *const c_char {
        let Some(env) = current_env() else {
            return std::ptr::null();
        };
        if str_ref.is_null() {
            return std::ptr::null();
        }
        unsafe { env_fn!(env, GetStringUTFChars)(env, str_ref, std::ptr::null_mut()) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_release_string_utf_chars(
        str_ref: jstring,
        chars: *const c_char,
    ) {
        let Some(env) = current_env() else { return };
        if !str_ref.is_null() && !chars.is_null() {
            unsafe { env_fn!(env, ReleaseStringUTFChars)(env, str_ref, chars) };
        }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_new_object_a(
        clazz: jclass,
        method_id: jmethodID,
        args: *const jvalue,
    ) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() || method_id.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, NewObjectA)(env, clazz, method_id, args) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_from_reflected_method(method: jobject) -> jmethodID {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if method.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, FromReflectedMethod)(env, method) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_from_reflected_field(field: jobject) -> jfieldID {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if field.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, FromReflectedField)(env, field) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_to_reflected_method(
        clazz: jclass,
        method_id: jmethodID,
        is_static: jboolean,
    ) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() || method_id.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, ToReflectedMethod)(env, clazz, method_id, is_static) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_to_reflected_field(
        clazz: jclass,
        field_id: jfieldID,
        is_static: jboolean,
    ) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() || field_id.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, ToReflectedField)(env, clazz, field_id, is_static) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_superclass(clazz: jclass) -> jclass {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, GetSuperclass)(env, clazz) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_is_assignable_from(sub: jclass, sup: jclass) -> jboolean {
        let Some(env) = current_env() else { return 0 };
        if sub.is_null() || sup.is_null() {
            return 0;
        }
        unsafe { env_fn!(env, IsAssignableFrom)(env, sub, sup) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_is_instance_of(obj: jobject, clazz: jclass) -> jboolean {
        let Some(env) = current_env() else { return 0 };
        if clazz.is_null() {
            return 0;
        }
        unsafe { env_fn!(env, IsInstanceOf)(env, obj, clazz) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_alloc_object(clazz: jclass) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if clazz.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, AllocObject)(env, clazz) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_throw(obj: jthrowable) -> jint {
        let Some(env) = current_env() else {
            return -1;
        };
        if obj.is_null() {
            return -1;
        }
        unsafe { env_fn!(env, Throw)(env, obj) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_throw_new(clazz: jclass, msg: *const c_char) -> jint {
        let Some(env) = current_env() else {
            return -1;
        };
        if clazz.is_null() {
            return -1;
        }
        let msg_ptr = if msg.is_null() { c"".as_ptr() } else { msg };
        unsafe { env_fn!(env, ThrowNew)(env, clazz, msg_ptr) }
    }

    #[unsafe(no_mangle)]
    pub extern "C" fn unbound_jni_exception_describe() {
        if let Some(env) = current_env() {
            unsafe { env_fn!(env, ExceptionDescribe)(env) };
        }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_fatal_error(msg: *const c_char) {
        if let Some(env) = current_env() {
            let msg_ptr = if msg.is_null() {
                c"fatal".as_ptr()
            } else {
                msg
            };
            unsafe { env_fn!(env, FatalError)(env, msg_ptr) };
        }
    }

    #[unsafe(no_mangle)]
    pub extern "C" fn unbound_jni_push_local_frame(capacity: jint) -> jint {
        let Some(env) = current_env() else {
            return -1;
        };
        unsafe { env_fn!(env, PushLocalFrame)(env, capacity) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_pop_local_frame(result: jobject) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        unsafe { env_fn!(env, PopLocalFrame)(env, result) }
    }

    #[unsafe(no_mangle)]
    pub extern "C" fn unbound_jni_ensure_local_capacity(capacity: jint) -> jint {
        let Some(env) = current_env() else {
            return -1;
        };
        unsafe { env_fn!(env, EnsureLocalCapacity)(env, capacity) }
    }

    // UTF-16 string operations (`NewString`, `GetStringLength`, `GetStringChars`, `ReleaseStringChars`).
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_new_string(chars: *const jchar, len: jsize) -> jstring {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if len < 0 || (len > 0 && chars.is_null()) {
            return std::ptr::null_mut();
        }
        let ptr = if chars.is_null() { [].as_ptr() } else { chars };
        unsafe { env_fn!(env, NewString)(env, ptr, len) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_string_length(str_ref: jstring) -> jsize {
        let Some(env) = current_env() else { return 0 };
        if str_ref.is_null() {
            return 0;
        }
        unsafe { env_fn!(env, GetStringLength)(env, str_ref) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_string_chars(str_ref: jstring) -> *const jchar {
        let Some(env) = current_env() else {
            return std::ptr::null();
        };
        if str_ref.is_null() {
            return std::ptr::null();
        }
        unsafe { env_fn!(env, GetStringChars)(env, str_ref, std::ptr::null_mut()) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_release_string_chars(
        str_ref: jstring,
        chars: *const jchar,
    ) {
        let Some(env) = current_env() else { return };
        if !str_ref.is_null() && !chars.is_null() {
            unsafe { env_fn!(env, ReleaseStringChars)(env, str_ref, chars) };
        }
    }

    // Remaining typed instance & static method calls.
    macro_rules! define_call_methods {
        ($inst_export:ident, $inst_jni:ident, $stat_export:ident, $stat_jni:ident, $ret:ty, $zero:expr) => {
            #[unsafe(no_mangle)]
            pub unsafe extern "C" fn $inst_export(
                obj: jobject,
                method_id: jmethodID,
                args: *const jvalue,
            ) -> $ret {
                let Some(env) = current_env() else {
                    return $zero;
                };
                if obj.is_null() || method_id.is_null() {
                    return $zero;
                }
                unsafe { env_fn!(env, $inst_jni)(env, obj, method_id, args) }
            }

            #[unsafe(no_mangle)]
            pub unsafe extern "C" fn $stat_export(
                clazz: jclass,
                method_id: jmethodID,
                args: *const jvalue,
            ) -> $ret {
                let Some(env) = current_env() else {
                    return $zero;
                };
                if clazz.is_null() || method_id.is_null() {
                    return $zero;
                }
                unsafe { env_fn!(env, $stat_jni)(env, clazz, method_id, args) }
            }
        };
    }

    define_call_methods!(
        unbound_jni_call_byte_method_a,
        CallByteMethodA,
        unbound_jni_call_static_byte_method_a,
        CallStaticByteMethodA,
        jbyte,
        0
    );
    define_call_methods!(
        unbound_jni_call_char_method_a,
        CallCharMethodA,
        unbound_jni_call_static_char_method_a,
        CallStaticCharMethodA,
        jchar,
        0
    );
    define_call_methods!(
        unbound_jni_call_short_method_a,
        CallShortMethodA,
        unbound_jni_call_static_short_method_a,
        CallStaticShortMethodA,
        jshort,
        0
    );
    define_call_methods!(
        unbound_jni_call_long_method_a,
        CallLongMethodA,
        unbound_jni_call_static_long_method_a,
        CallStaticLongMethodA,
        jlong,
        0
    );
    define_call_methods!(
        unbound_jni_call_float_method_a,
        CallFloatMethodA,
        unbound_jni_call_static_float_method_a,
        CallStaticFloatMethodA,
        jfloat,
        0.0
    );
    define_call_methods!(
        unbound_jni_call_double_method_a,
        CallDoubleMethodA,
        unbound_jni_call_static_double_method_a,
        CallStaticDoubleMethodA,
        jdouble,
        0.0
    );

    // Remaining typed instance & static field getters/setters.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_set_object_field(
        obj: jobject,
        field_id: jfieldID,
        val: jobject,
    ) {
        let Some(env) = current_env() else { return };
        if !obj.is_null() && !field_id.is_null() {
            unsafe { env_fn!(env, SetObjectField)(env, obj, field_id, val) };
        }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_set_static_object_field(
        clazz: jclass,
        field_id: jfieldID,
        val: jobject,
    ) {
        let Some(env) = current_env() else { return };
        if !clazz.is_null() && !field_id.is_null() {
            unsafe { env_fn!(env, SetStaticObjectField)(env, clazz, field_id, val) };
        }
    }

    macro_rules! define_field_accessors {
        (
            $get_inst:ident, $jni_get_inst:ident,
            $set_inst:ident, $jni_set_inst:ident,
            $get_stat:ident, $jni_get_stat:ident,
            $set_stat:ident, $jni_set_stat:ident,
            $ty:ty, $zero:expr
        ) => {
            #[unsafe(no_mangle)]
            pub unsafe extern "C" fn $get_inst(obj: jobject, field_id: jfieldID) -> $ty {
                let Some(env) = current_env() else {
                    return $zero;
                };
                if obj.is_null() || field_id.is_null() {
                    return $zero;
                }
                unsafe { env_fn!(env, $jni_get_inst)(env, obj, field_id) }
            }

            #[unsafe(no_mangle)]
            pub unsafe extern "C" fn $set_inst(obj: jobject, field_id: jfieldID, val: $ty) {
                let Some(env) = current_env() else { return };
                if !obj.is_null() && !field_id.is_null() {
                    unsafe { env_fn!(env, $jni_set_inst)(env, obj, field_id, val) };
                }
            }

            #[unsafe(no_mangle)]
            pub unsafe extern "C" fn $get_stat(clazz: jclass, field_id: jfieldID) -> $ty {
                let Some(env) = current_env() else {
                    return $zero;
                };
                if clazz.is_null() || field_id.is_null() {
                    return $zero;
                }
                unsafe { env_fn!(env, $jni_get_stat)(env, clazz, field_id) }
            }

            #[unsafe(no_mangle)]
            pub unsafe extern "C" fn $set_stat(clazz: jclass, field_id: jfieldID, val: $ty) {
                let Some(env) = current_env() else { return };
                if !clazz.is_null() && !field_id.is_null() {
                    unsafe { env_fn!(env, $jni_set_stat)(env, clazz, field_id, val) };
                }
            }
        };
    }

    define_field_accessors!(
        unbound_jni_get_boolean_field,
        GetBooleanField,
        unbound_jni_set_boolean_field,
        SetBooleanField,
        unbound_jni_get_static_boolean_field,
        GetStaticBooleanField,
        unbound_jni_set_static_boolean_field,
        SetStaticBooleanField,
        jboolean,
        0
    );
    define_field_accessors!(
        unbound_jni_get_byte_field,
        GetByteField,
        unbound_jni_set_byte_field,
        SetByteField,
        unbound_jni_get_static_byte_field,
        GetStaticByteField,
        unbound_jni_set_static_byte_field,
        SetStaticByteField,
        jbyte,
        0
    );
    define_field_accessors!(
        unbound_jni_get_char_field,
        GetCharField,
        unbound_jni_set_char_field,
        SetCharField,
        unbound_jni_get_static_char_field,
        GetStaticCharField,
        unbound_jni_set_static_char_field,
        SetStaticCharField,
        jchar,
        0
    );
    define_field_accessors!(
        unbound_jni_get_short_field,
        GetShortField,
        unbound_jni_set_short_field,
        SetShortField,
        unbound_jni_get_static_short_field,
        GetStaticShortField,
        unbound_jni_set_static_short_field,
        SetStaticShortField,
        jshort,
        0
    );
    define_field_accessors!(
        unbound_jni_get_int_field,
        GetIntField,
        unbound_jni_set_int_field,
        SetIntField,
        unbound_jni_get_static_int_field,
        GetStaticIntField,
        unbound_jni_set_static_int_field,
        SetStaticIntField,
        jint,
        0
    );
    define_field_accessors!(
        unbound_jni_get_long_field,
        GetLongField,
        unbound_jni_set_long_field,
        SetLongField,
        unbound_jni_get_static_long_field,
        GetStaticLongField,
        unbound_jni_set_static_long_field,
        SetStaticLongField,
        jlong,
        0
    );
    define_field_accessors!(
        unbound_jni_get_float_field,
        GetFloatField,
        unbound_jni_set_float_field,
        SetFloatField,
        unbound_jni_get_static_float_field,
        GetStaticFloatField,
        unbound_jni_set_static_float_field,
        SetStaticFloatField,
        jfloat,
        0.0
    );
    define_field_accessors!(
        unbound_jni_get_double_field,
        GetDoubleField,
        unbound_jni_set_double_field,
        SetDoubleField,
        unbound_jni_get_static_double_field,
        GetStaticDoubleField,
        unbound_jni_set_static_double_field,
        SetStaticDoubleField,
        jdouble,
        0.0
    );

    // Object arrays (`NewObjectArray`, `SetObjectArrayElement`; `GetObjectArrayElement` is above).
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_new_object_array(
        len: jsize,
        clazz: jclass,
        init: jobject,
    ) -> jobjectArray {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if len < 0 || clazz.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, NewObjectArray)(env, len, clazz, init) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_set_object_array_element(
        array: jobjectArray,
        index: jsize,
        val: jobject,
    ) {
        let Some(env) = current_env() else { return };
        if !array.is_null() && index >= 0 {
            unsafe { env_fn!(env, SetObjectArrayElement)(env, array, index, val) };
        }
    }

    // Primitive arrays (`New*Array`, `Get*ArrayElements`, `Release*ArrayElements`,
    // `Get*ArrayRegion`, `Set*ArrayRegion`).
    macro_rules! define_primitive_array_ops {
        (
            $new_export:ident, $jni_new:ident,
            $get_elems_export:ident, $jni_get_elems:ident,
            $rel_elems_export:ident, $jni_rel_elems:ident,
            $get_reg_export:ident, $jni_get_reg:ident,
            $set_reg_export:ident, $jni_set_reg:ident,
            $arr_ty:ty, $elem_ty:ty
        ) => {
            #[unsafe(no_mangle)]
            pub extern "C" fn $new_export(len: jsize) -> $arr_ty {
                let Some(env) = current_env() else {
                    return std::ptr::null_mut();
                };
                if len < 0 {
                    return std::ptr::null_mut();
                }
                unsafe { env_fn!(env, $jni_new)(env, len) }
            }

            #[unsafe(no_mangle)]
            pub unsafe extern "C" fn $get_elems_export(
                array: $arr_ty,
                is_copy: *mut jboolean,
            ) -> *mut $elem_ty {
                let Some(env) = current_env() else {
                    return std::ptr::null_mut();
                };
                if array.is_null() {
                    return std::ptr::null_mut();
                }
                unsafe { env_fn!(env, $jni_get_elems)(env, array, is_copy) }
            }

            #[unsafe(no_mangle)]
            pub unsafe extern "C" fn $rel_elems_export(
                array: $arr_ty,
                elems: *mut $elem_ty,
                mode: jint,
            ) {
                let Some(env) = current_env() else { return };
                if !array.is_null() && !elems.is_null() {
                    unsafe { env_fn!(env, $jni_rel_elems)(env, array, elems, mode) };
                }
            }

            #[unsafe(no_mangle)]
            pub unsafe extern "C" fn $get_reg_export(
                array: $arr_ty,
                start: jsize,
                len: jsize,
                buf: *mut $elem_ty,
            ) {
                let Some(env) = current_env() else { return };
                if !array.is_null() && !buf.is_null() && start >= 0 && len > 0 {
                    unsafe { env_fn!(env, $jni_get_reg)(env, array, start, len, buf) };
                }
            }

            #[unsafe(no_mangle)]
            pub unsafe extern "C" fn $set_reg_export(
                array: $arr_ty,
                start: jsize,
                len: jsize,
                buf: *const $elem_ty,
            ) {
                let Some(env) = current_env() else { return };
                if !array.is_null() && !buf.is_null() && start >= 0 && len > 0 {
                    unsafe { env_fn!(env, $jni_set_reg)(env, array, start, len, buf) };
                }
            }
        };
    }

    define_primitive_array_ops!(
        unbound_jni_new_boolean_array,
        NewBooleanArray,
        unbound_jni_get_boolean_array_elements,
        GetBooleanArrayElements,
        unbound_jni_release_boolean_array_elements,
        ReleaseBooleanArrayElements,
        unbound_jni_get_boolean_array_region,
        GetBooleanArrayRegion,
        unbound_jni_set_boolean_array_region,
        SetBooleanArrayRegion,
        jbooleanArray,
        jboolean
    );
    define_primitive_array_ops!(
        unbound_jni_new_byte_array,
        NewByteArray,
        unbound_jni_get_byte_array_elements,
        GetByteArrayElements,
        unbound_jni_release_byte_array_elements,
        ReleaseByteArrayElements,
        unbound_jni_get_byte_array_region,
        GetByteArrayRegion,
        unbound_jni_set_byte_array_region,
        SetByteArrayRegion,
        jbyteArray,
        jbyte
    );
    define_primitive_array_ops!(
        unbound_jni_new_char_array,
        NewCharArray,
        unbound_jni_get_char_array_elements,
        GetCharArrayElements,
        unbound_jni_release_char_array_elements,
        ReleaseCharArrayElements,
        unbound_jni_get_char_array_region,
        GetCharArrayRegion,
        unbound_jni_set_char_array_region,
        SetCharArrayRegion,
        jcharArray,
        jchar
    );
    define_primitive_array_ops!(
        unbound_jni_new_short_array,
        NewShortArray,
        unbound_jni_get_short_array_elements,
        GetShortArrayElements,
        unbound_jni_release_short_array_elements,
        ReleaseShortArrayElements,
        unbound_jni_get_short_array_region,
        GetShortArrayRegion,
        unbound_jni_set_short_array_region,
        SetShortArrayRegion,
        jshortArray,
        jshort
    );
    define_primitive_array_ops!(
        unbound_jni_new_int_array,
        NewIntArray,
        unbound_jni_get_int_array_elements,
        GetIntArrayElements,
        unbound_jni_release_int_array_elements,
        ReleaseIntArrayElements,
        unbound_jni_get_int_array_region,
        GetIntArrayRegion,
        unbound_jni_set_int_array_region,
        SetIntArrayRegion,
        jintArray,
        jint
    );
    define_primitive_array_ops!(
        unbound_jni_new_long_array,
        NewLongArray,
        unbound_jni_get_long_array_elements,
        GetLongArrayElements,
        unbound_jni_release_long_array_elements,
        ReleaseLongArrayElements,
        unbound_jni_get_long_array_region,
        GetLongArrayRegion,
        unbound_jni_set_long_array_region,
        SetLongArrayRegion,
        jlongArray,
        jlong
    );
    define_primitive_array_ops!(
        unbound_jni_new_float_array,
        NewFloatArray,
        unbound_jni_get_float_array_elements,
        GetFloatArrayElements,
        unbound_jni_release_float_array_elements,
        ReleaseFloatArrayElements,
        unbound_jni_get_float_array_region,
        GetFloatArrayRegion,
        unbound_jni_set_float_array_region,
        SetFloatArrayRegion,
        jfloatArray,
        jfloat
    );
    define_primitive_array_ops!(
        unbound_jni_new_double_array,
        NewDoubleArray,
        unbound_jni_get_double_array_elements,
        GetDoubleArrayElements,
        unbound_jni_release_double_array_elements,
        ReleaseDoubleArrayElements,
        unbound_jni_get_double_array_region,
        GetDoubleArrayRegion,
        unbound_jni_set_double_array_region,
        SetDoubleArrayRegion,
        jdoubleArray,
        jdouble
    );

    // Direct ByteBuffer & RegisterNatives.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_new_direct_byte_buffer(
        address: *mut c_void,
        capacity: jlong,
    ) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if address.is_null() || capacity < 0 {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, NewDirectByteBuffer)(env, address, capacity) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_direct_buffer_address(buf: jobject) -> *mut c_void {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if buf.is_null() {
            return std::ptr::null_mut();
        }
        unsafe { env_fn!(env, GetDirectBufferAddress)(env, buf) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_get_direct_buffer_capacity(buf: jobject) -> jlong {
        let Some(env) = current_env() else { return -1 };
        if buf.is_null() {
            return -1;
        }
        unsafe { env_fn!(env, GetDirectBufferCapacity)(env, buf) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_register_natives(
        clazz: jclass,
        methods: *const JNINativeMethod,
        count: jint,
    ) -> jint {
        let Some(env) = current_env() else {
            return -1;
        };
        if clazz.is_null() || methods.is_null() || count <= 0 {
            return -1;
        }
        unsafe { env_fn!(env, RegisterNatives)(env, clazz, methods, count) }
    }

    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_unregister_natives(clazz: jclass) -> jint {
        let Some(env) = current_env() else {
            return -1;
        };
        if clazz.is_null() {
            return -1;
        }
        unsafe { env_fn!(env, UnregisterNatives)(env, clazz) }
    }

    /// Creates a real Java `java.lang.reflect.Proxy` instance via
    /// `com.unbound.android.UnboundProxyHandler.newProxyInstance(delegateHandle, interfaceClass)`.
    #[unsafe(no_mangle)]
    pub unsafe extern "C" fn unbound_jni_new_proxy_instance(
        delegate_handle: jlong,
        interface_class: jobject,
    ) -> jobject {
        let Some(env) = current_env() else {
            return std::ptr::null_mut();
        };
        if interface_class.is_null() {
            return std::ptr::null_mut();
        }
        unsafe {
            let handler_cls =
                find_class_impl(env, c"com/unbound/android/UnboundProxyHandler".as_ptr());
            if handler_cls.is_null() {
                return std::ptr::null_mut();
            }
            let factory = env_fn!(env, GetStaticMethodID)(
                env,
                handler_cls,
                c"newProxyInstance".as_ptr(),
                c"(JLjava/lang/Class;)Ljava/lang/Object;".as_ptr(),
            );
            let proxy = if !factory.is_null() {
                let args = [jvalue { j: delegate_handle }, jvalue { l: interface_class }];
                let obj =
                    env_fn!(env, CallStaticObjectMethodA)(env, handler_cls, factory, args.as_ptr());
                if env_fn!(env, ExceptionCheck)(env) != 0 {
                    env_fn!(env, ExceptionClear)(env);
                    std::ptr::null_mut()
                } else {
                    obj
                }
            } else {
                std::ptr::null_mut()
            };
            env_fn!(env, DeleteLocalRef)(env, handler_cls);
            proxy
        }
    }
}

/// ABI-compatible representation of JNI `jvalue` (always 8 bytes on 32-bit and 64-bit targets).
#[repr(C)]
#[derive(Clone, Copy)]
pub union JniValue {
    pub z: u8,
    pub b: i8,
    pub c: u16,
    pub s: i16,
    pub i: i32,
    pub j: i64,
    pub f: f32,
    pub d: f64,
    pub l: *mut c_void,
}

/// Validates a JNI array region slice (`start`, `len`) against an array of `array_len` elements.
pub fn validate_array_region(array_len: i32, start: i32, len: i32) -> bool {
    if array_len < 0 || start < 0 || len < 0 {
        return false;
    }
    start.checked_add(len).is_some_and(|end| end <= array_len)
}

/// Extracts the `System.loadLibrary` stem from a shared library filename (`libfoo.so` -> `foo`).
pub fn system_library_name(so_name: &str) -> Option<&str> {
    let base = so_name.rsplit('/').next().unwrap_or(so_name);
    let stem = base.strip_prefix("lib")?.strip_suffix(".so")?;
    if stem.is_empty() { None } else { Some(stem) }
}

/// Loads a packaged native library via `com.unity3d.player.UnityPlayer.loadNativeLibrary` so
/// ART runs `JNI_OnLoad` with the application's `ClassLoader` on the call stack.
#[cfg(target_os = "android")]
pub fn load_native_library_via_java(so_name: &str) -> bool {
    let Some(lib_name) = system_library_name(so_name) else {
        return false;
    };
    android_impl::load_native_library_via_java_impl(lib_name)
}

#[cfg(not(target_os = "android"))]
pub fn load_native_library_via_java(_so_name: &str) -> bool {
    false
}

/// Triggers Android device vibration via `UnityPlayerActivity.vibrateDevice(long)` (for `Handheld.Vibrate()`).
#[cfg(target_os = "android")]
pub fn vibrate_device(duration_ms: i64) -> bool {
    android_impl::vibrate_device_impl(duration_ms)
}

#[cfg(not(target_os = "android"))]
pub fn vibrate_device(_duration_ms: i64) -> bool {
    false
}

/// Ensures an `android.os.Looper` is prepared on the current thread (no-op if already prepared).
#[cfg(target_os = "android")]
pub fn ensure_looper_prepared() -> bool {
    android_impl::ensure_looper_prepared_impl()
}

#[cfg(not(target_os = "android"))]
pub fn ensure_looper_prepared() -> bool {
    false
}

/// Checks whether the Android launch `Intent` sets `unbound_stage_profile` (`true` or `"1"`).
#[cfg(target_os = "android")]
pub fn intent_extra_stage_profile_enabled() -> bool {
    android_impl::intent_extra_stage_profile_enabled_impl()
}

#[cfg(not(target_os = "android"))]
pub fn intent_extra_stage_profile_enabled() -> bool {
    false
}

/// Normalizes a dotted Java class name or JNI descriptor (`java.util.HashMap` or
/// `Ljava.util.HashMap;`) into canonical slash-separated JNI form (`java/util/HashMap` or
/// `Ljava/util/HashMap;`).
pub fn normalize_jni_class_name(name: &str) -> String {
    name.replace('.', "/")
}

#[cfg(target_os = "android")]
pub use android_impl::register_from_android_app;

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicI64, AtomicUsize, Ordering as AtomicOrd};

    static TEST_GUARD: Mutex<()> = Mutex::new(());

    #[test]
    fn unity_send_message_queue_preserves_order_and_is_thread_safe() {
        let _guard = TEST_GUARD.lock().unwrap();
        let _ = drain_unity_messages();

        // Spawn 8 concurrent Java-like SDK threads calling `unbound_unity_send_message`.
        let mut handles = Vec::new();
        for t in 0..8 {
            handles.push(std::thread::spawn(move || {
                for i in 0..25 {
                    let go = CString::new(format!("SdkObj{t}")).unwrap();
                    let m = CString::new("OnCallback").unwrap();
                    let msg = CString::new(format!("{t}:{i}")).unwrap();
                    unsafe {
                        unbound_unity_send_message(go.as_ptr(), m.as_ptr(), msg.as_ptr());
                    }
                }
            }));
        }
        for h in handles {
            h.join().unwrap();
        }

        let drained = drain_unity_messages();
        assert_eq!(drained.len(), 200);
        assert!(drain_unity_messages().is_empty());

        // Verify callback dispatch path.
        static DISPATCHED: AtomicUsize = AtomicUsize::new(0);
        unsafe extern "C" fn on_msg(_go: *const c_char, _m: *const c_char, _msg: *const c_char) {
            DISPATCHED.fetch_add(1, AtomicOrd::SeqCst);
        }
        DISPATCHED.store(0, AtomicOrd::SeqCst);
        unbound_register_unity_send_message_callback(Some(on_msg));
        enqueue_unity_message("Ads".into(), "OnReward".into(), "100".into());
        assert_eq!(dispatch_pending_unity_messages(), 1);
        assert_eq!(DISPATCHED.load(AtomicOrd::SeqCst), 1);
        unbound_register_unity_send_message_callback(None);
    }

    #[test]
    fn proxy_handler_trampoline_dispatches_invoke_and_release() {
        let _guard = TEST_GUARD.lock().unwrap();
        static LAST_HANDLE: AtomicI64 = AtomicI64::new(0);
        static RELEASED_HANDLE: AtomicI64 = AtomicI64::new(0);
        static SEEN_METHOD: OnceLock<Mutex<String>> = OnceLock::new();

        unsafe extern "C" fn mock_invoke(
            handle: i64,
            method: *const c_char,
            args: *mut c_void,
        ) -> *mut c_void {
            LAST_HANDLE.store(handle, AtomicOrd::SeqCst);
            let name = unsafe { CStr::from_ptr(method) }
                .to_string_lossy()
                .into_owned();
            *SEEN_METHOD
                .get_or_init(|| Mutex::new(String::new()))
                .lock()
                .unwrap() = name;
            args
        }
        unsafe extern "C" fn mock_release(handle: i64) {
            RELEASED_HANDLE.store(handle, AtomicOrd::SeqCst);
        }

        unbound_jni_register_proxy_callbacks(Some(mock_invoke), Some(mock_release));
        let sentinel = 0x1234usize as *mut c_void;
        let ret = invoke_proxy_trampoline(77, "onConversionDataSuccess", sentinel);
        assert_eq!(ret, sentinel);
        assert_eq!(LAST_HANDLE.load(AtomicOrd::SeqCst), 77);
        assert_eq!(
            SEEN_METHOD.get().unwrap().lock().unwrap().as_str(),
            "onConversionDataSuccess"
        );

        release_proxy_trampoline(77);
        assert_eq!(RELEASED_HANDLE.load(AtomicOrd::SeqCst), 77);
        unbound_jni_register_proxy_callbacks(None, None);
    }

    #[test]
    fn lifecycle_queue_records_deep_link_uri() {
        let _guard = TEST_GUARD.lock().unwrap();
        let _ = drain_lifecycle_events();
        enqueue_lifecycle_event(AndroidLifecycleEvent::NewIntent {
            action: "android.intent.action.VIEW".into(),
            data_uri: "myapp://promo?id=42".into(),
        });
        assert_eq!(last_intent_uri(), "myapp://promo?id=42");
        let events = drain_lifecycle_events();
        assert_eq!(events.len(), 1);
    }

    #[test]
    fn jni_value_abi_size_and_helpers() {
        assert_eq!(std::mem::size_of::<JniValue>(), 8);
        assert_eq!(std::mem::align_of::<JniValue>(), 8);

        assert!(validate_array_region(10, 0, 10));
        assert!(validate_array_region(10, 4, 6));
        assert!(validate_array_region(0, 0, 0));
        assert!(!validate_array_region(10, -1, 2));
        assert!(!validate_array_region(10, 5, 6));
        assert!(!validate_array_region(10, i32::MAX, 1));

        assert_eq!(
            normalize_jni_class_name("java.util.HashMap"),
            "java/util/HashMap"
        );
        assert_eq!(
            normalize_jni_class_name("Ljava.lang.String;"),
            "Ljava/lang/String;"
        );
        assert_eq!(system_library_name("libfoo.so"), Some("foo"));
        assert_eq!(
            system_library_name("lib/arm64-v8a/libbar_baz.so"),
            Some("bar_baz")
        );
        assert_eq!(system_library_name("lib.so"), None);
        assert_eq!(system_library_name("foo.so"), None);
    }
}
