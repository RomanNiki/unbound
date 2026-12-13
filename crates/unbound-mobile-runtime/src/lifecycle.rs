//! Shared mobile `UnitySendMessage` queue and application lifecycle event queue.

use std::collections::VecDeque;
use std::ffi::{CStr, CString, c_char};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Mutex, OnceLock};

/// Test serialization lock for crates testing the shared lifecycle queue concurrently.
pub static LIFECYCLE_TEST_LOCK: Mutex<()> = Mutex::new(());

/// A queued `UnitySendMessage(obj, method, msg)` delivery targeting the managed scene.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UnityMessage {
    pub game_object: String,
    pub method: String,
    pub message: String,
}

/// Optional host callback invoked whenever a `UnitySendMessage` arrives.
pub type MessageCallback = unsafe extern "C" fn(*const c_char, *const c_char, *const c_char);

/// Numeric lifecycle event codes forwarded from native platform bridges (`UnityAppController.mm`).
pub mod lifecycle_code {
    pub const DID_FINISH_LAUNCHING: i32 = 0;
    pub const DID_BECOME_ACTIVE: i32 = 1;
    pub const WILL_RESIGN_ACTIVE: i32 = 2;
    pub const DID_ENTER_BACKGROUND: i32 = 3;
    pub const WILL_ENTER_FOREGROUND: i32 = 4;
    pub const WILL_TERMINATE: i32 = 5;
    pub const OPEN_URL: i32 = 6;
    pub const CONTINUE_USER_ACTIVITY: i32 = 7;
    pub const MEMORY_WARNING: i32 = 8;
}

/// Mobile application lifecycle notification forwarded from OS callbacks.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum MobileLifecycleEvent {
    DidFinishLaunching,
    DidBecomeActive,
    WillResignActive,
    DidEnterBackground,
    WillEnterForeground,
    WillTerminate,
    OpenUrl(String),
    ContinueUserActivity(String),
    MemoryWarning,
}

impl MobileLifecycleEvent {
    pub fn from_code(kind: i32, payload: Option<String>) -> Option<Self> {
        match kind {
            lifecycle_code::DID_FINISH_LAUNCHING => Some(Self::DidFinishLaunching),
            lifecycle_code::DID_BECOME_ACTIVE => Some(Self::DidBecomeActive),
            lifecycle_code::WILL_RESIGN_ACTIVE => Some(Self::WillResignActive),
            lifecycle_code::DID_ENTER_BACKGROUND => Some(Self::DidEnterBackground),
            lifecycle_code::WILL_ENTER_FOREGROUND => Some(Self::WillEnterForeground),
            lifecycle_code::WILL_TERMINATE => Some(Self::WillTerminate),
            lifecycle_code::OPEN_URL => Some(Self::OpenUrl(payload.unwrap_or_default())),
            lifecycle_code::CONTINUE_USER_ACTIVITY => {
                Some(Self::ContinueUserActivity(payload.unwrap_or_default()))
            }
            lifecycle_code::MEMORY_WARNING => Some(Self::MemoryWarning),
            _ => None,
        }
    }

    pub fn code(&self) -> i32 {
        match self {
            Self::DidFinishLaunching => lifecycle_code::DID_FINISH_LAUNCHING,
            Self::DidBecomeActive => lifecycle_code::DID_BECOME_ACTIVE,
            Self::WillResignActive => lifecycle_code::WILL_RESIGN_ACTIVE,
            Self::DidEnterBackground => lifecycle_code::DID_ENTER_BACKGROUND,
            Self::WillEnterForeground => lifecycle_code::WILL_ENTER_FOREGROUND,
            Self::WillTerminate => lifecycle_code::WILL_TERMINATE,
            Self::OpenUrl(_) => lifecycle_code::OPEN_URL,
            Self::ContinueUserActivity(_) => lifecycle_code::CONTINUE_USER_ACTIVITY,
            Self::MemoryWarning => lifecycle_code::MEMORY_WARNING,
        }
    }

    pub fn payload(&self) -> Option<&str> {
        match self {
            Self::OpenUrl(s) | Self::ContinueUserActivity(s) => Some(s.as_str()),
            _ => None,
        }
    }

    pub fn to_code_and_payload(&self) -> (i32, Option<&str>) {
        (self.code(), self.payload())
    }
}

static MESSAGE_PENDING: AtomicUsize = AtomicUsize::new(0);
static LIFECYCLE_PENDING: AtomicUsize = AtomicUsize::new(0);

fn message_queue() -> &'static Mutex<VecDeque<UnityMessage>> {
    static QUEUE: OnceLock<Mutex<VecDeque<UnityMessage>>> = OnceLock::new();
    QUEUE.get_or_init(|| Mutex::new(VecDeque::new()))
}

fn lifecycle_queue() -> &'static Mutex<VecDeque<MobileLifecycleEvent>> {
    static QUEUE: OnceLock<Mutex<VecDeque<MobileLifecycleEvent>>> = OnceLock::new();
    QUEUE.get_or_init(|| Mutex::new(VecDeque::new()))
}

fn message_sink() -> &'static Mutex<Option<MessageCallback>> {
    static SINK: OnceLock<Mutex<Option<MessageCallback>>> = OnceLock::new();
    SINK.get_or_init(|| Mutex::new(None))
}

/// Registers (or clears) a managed sink callback for `UnitySendMessage`.
pub fn set_message_sink(sink: Option<MessageCallback>) {
    *message_sink()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner()) = sink;
}

/// Enqueues a `UnitySendMessage` call and immediately forwards it to the registered sink if one
/// is installed.
pub fn enqueue_unity_message(game_object: String, method: String, message: String) {
    let sink = *message_sink()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let entry = UnityMessage {
        game_object,
        method,
        message,
    };
    if let Some(cb) = sink {
        if let (Ok(o), Ok(m), Ok(p)) = (
            CString::new(entry.game_object.as_str()),
            CString::new(entry.method.as_str()),
            CString::new(entry.message.as_str()),
        ) {
            unsafe {
                cb(o.as_ptr(), m.as_ptr(), p.as_ptr());
            }
            return;
        }
    }
    let mut queue = message_queue()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    queue.push_back(entry);
    MESSAGE_PENDING.store(queue.len(), Ordering::Release);
}

/// Enqueues a `UnitySendMessage` from C NUL-terminated strings.
///
/// # Safety
/// Non-null pointers must reference valid NUL-terminated C strings.
pub unsafe fn enqueue_unity_message_cstr(
    obj: *const c_char,
    method: *const c_char,
    msg: *const c_char,
) {
    let read = |p: *const c_char| -> String {
        if p.is_null() {
            String::new()
        } else {
            unsafe { CStr::from_ptr(p) }.to_string_lossy().into_owned()
        }
    };
    enqueue_unity_message(read(obj), read(method), read(msg));
}

/// Drains all buffered `UnitySendMessage` deliveries in FIFO order.
pub fn drain_unity_messages() -> Vec<UnityMessage> {
    if MESSAGE_PENDING.load(Ordering::Acquire) == 0 {
        return Vec::new();
    }
    let mut queue = message_queue()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let drained = queue.drain(..).collect();
    MESSAGE_PENDING.store(0, Ordering::Release);
    drained
}

/// Dispatches all buffered `UnitySendMessage` deliveries to the registered sink, returning how
/// many were delivered.
pub fn dispatch_pending_unity_messages() -> usize {
    if MESSAGE_PENDING.load(Ordering::Acquire) == 0 {
        return 0;
    }
    let sink = *message_sink()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let Some(cb) = sink else {
        return 0;
    };
    let pending = drain_unity_messages();
    let mut delivered = 0;
    for msg in pending {
        if let (Ok(o), Ok(m), Ok(p)) = (
            CString::new(msg.game_object.as_str()),
            CString::new(msg.method.as_str()),
            CString::new(msg.message.as_str()),
        ) {
            unsafe {
                cb(o.as_ptr(), m.as_ptr(), p.as_ptr());
            }
            delivered += 1;
        }
    }
    delivered
}

/// Enqueues a mobile application lifecycle notification.
pub fn enqueue_lifecycle_event(event: MobileLifecycleEvent) {
    let mut queue = lifecycle_queue()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    queue.push_back(event);
    LIFECYCLE_PENDING.store(queue.len(), Ordering::Release);
}

/// Drains all buffered lifecycle events in FIFO order.
pub fn drain_lifecycle_events() -> Vec<MobileLifecycleEvent> {
    if LIFECYCLE_PENDING.load(Ordering::Acquire) == 0 {
        return Vec::new();
    }
    let mut queue = lifecycle_queue()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner());
    let drained = queue.drain(..).collect();
    LIFECYCLE_PENDING.store(0, Ordering::Release);
    drained
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn lifecycle_codes_roundtrip() {
        let ev = MobileLifecycleEvent::from_code(
            lifecycle_code::OPEN_URL,
            Some("unbound://play".to_string()),
        )
        .unwrap();
        assert_eq!(ev.code(), lifecycle_code::OPEN_URL);
        assert_eq!(ev.payload(), Some("unbound://play"));
        assert!(MobileLifecycleEvent::from_code(999, None).is_none());
    }
}
