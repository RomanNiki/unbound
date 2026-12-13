use serde::{Deserialize, Serialize};
use std::{
    collections::VecDeque,
    fmt,
    str::FromStr,
    sync::{
        Condvar, Mutex, RwLock,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

pub const DEFAULT_CONSOLE_CAPACITY: usize = 4096;

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SessionPhase {
    #[default]
    Starting,
    Edit,
    EnteringPlay,
    Play,
    Paused,
    ExitingPlay,
    Compiling,
    ReloadingDomain,
    ShuttingDown,
}

impl SessionPhase {
    pub fn is_busy(self) -> bool {
        matches!(
            self,
            Self::Starting
                | Self::EnteringPlay
                | Self::ExitingPlay
                | Self::Compiling
                | Self::ReloadingDomain
        )
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Starting => "starting",
            Self::Edit => "edit",
            Self::EnteringPlay => "entering_play",
            Self::Play => "play",
            Self::Paused => "paused",
            Self::ExitingPlay => "exiting_play",
            Self::Compiling => "compiling",
            Self::ReloadingDomain => "reloading_domain",
            Self::ShuttingDown => "shutting_down",
        }
    }
}

impl fmt::Display for SessionPhase {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum ConsoleLevel {
    Log,
    Warning,
    Error,
    Assert,
    Exception,
}

impl ConsoleLevel {
    /// Maps Unity's `UnityEngine.LogType` enum integer value to [`ConsoleLevel`].
    ///
    /// Unity `LogType`: 0 = Error, 1 = Assert, 2 = Warning, 3 = Log, 4 = Exception.
    pub fn from_unity_log_type(log_type: i32) -> Self {
        match log_type {
            0 => Self::Error,
            1 => Self::Assert,
            2 => Self::Warning,
            3 => Self::Log,
            4 => Self::Exception,
            _ => Self::Log,
        }
    }

    pub fn parse(value: &str) -> Option<Self> {
        match value.trim().to_ascii_lowercase().as_str() {
            "log" | "info" => Some(Self::Log),
            "warning" | "warn" => Some(Self::Warning),
            "error" => Some(Self::Error),
            "assert" => Some(Self::Assert),
            "exception" => Some(Self::Exception),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Log => "log",
            Self::Warning => "warning",
            Self::Error => "error",
            Self::Assert => "assert",
            Self::Exception => "exception",
        }
    }
}

impl FromStr for ConsoleLevel {
    type Err = String;

    fn from_str(s: &str) -> Result<Self, Self::Err> {
        Self::parse(s).ok_or_else(|| format!("unknown console level: {s}"))
    }
}

impl fmt::Display for ConsoleLevel {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ConsoleEntry {
    pub seq: u64,
    pub timestamp_ms: u64,
    pub level: ConsoleLevel,
    pub message: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub stack_trace: Option<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct ConsoleCounts {
    pub total: usize,
    pub logs: usize,
    pub warnings: usize,
    pub errors: usize,
    pub exceptions: usize,
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct ConsoleQueryResult {
    pub total: usize,
    pub filtered: usize,
    pub entries: Vec<ConsoleEntry>,
}

pub struct ConsoleBuffer {
    entries: VecDeque<ConsoleEntry>,
    capacity: usize,
    next_seq: u64,
}

impl Default for ConsoleBuffer {
    fn default() -> Self {
        Self::new(DEFAULT_CONSOLE_CAPACITY)
    }
}

impl ConsoleBuffer {
    pub fn new(capacity: usize) -> Self {
        Self {
            entries: VecDeque::with_capacity(capacity.min(DEFAULT_CONSOLE_CAPACITY)),
            capacity,
            next_seq: 1,
        }
    }

    pub fn push(&mut self, level: ConsoleLevel, text: &str) -> u64 {
        let (message, stack_trace) = split_message_and_stack_trace(text);
        self.push_parts(level, message, stack_trace)
    }

    pub fn push_parts(
        &mut self,
        level: ConsoleLevel,
        message: String,
        stack_trace: Option<String>,
    ) -> u64 {
        let seq = self.next_seq;
        self.next_seq = self.next_seq.saturating_add(1);
        let timestamp_ms = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_millis() as u64)
            .unwrap_or(0);

        if self.capacity > 0 {
            if self.entries.len() >= self.capacity {
                self.entries.pop_front();
            }
            self.entries.push_back(ConsoleEntry {
                seq,
                timestamp_ms,
                level,
                message,
                stack_trace,
            });
        }

        seq
    }

    pub fn clear(&mut self) -> usize {
        let count = self.entries.len();
        self.entries.clear();
        count
    }

    pub fn latest_seq(&self) -> u64 {
        self.next_seq.saturating_sub(1)
    }

    pub fn counts(&self) -> ConsoleCounts {
        let mut counts = ConsoleCounts {
            total: self.entries.len(),
            ..ConsoleCounts::default()
        };
        for entry in &self.entries {
            match entry.level {
                ConsoleLevel::Log => counts.logs += 1,
                ConsoleLevel::Warning => counts.warnings += 1,
                ConsoleLevel::Error | ConsoleLevel::Assert => counts.errors += 1,
                ConsoleLevel::Exception => counts.exceptions += 1,
            }
        }
        counts
    }

    pub fn query(
        &self,
        levels: Option<&[ConsoleLevel]>,
        search: Option<&str>,
        use_regex: bool,
        offset: usize,
        limit: usize,
    ) -> Result<ConsoleQueryResult, String> {
        let matcher = TextMatcher::compile(search, use_regex)?;
        let total = self.entries.len();
        let mut filtered = 0usize;
        let mut out = Vec::new();

        for entry in &self.entries {
            if !entry_matches(entry, levels, &matcher) {
                continue;
            }
            if filtered >= offset && out.len() < limit {
                out.push(entry.clone());
            }
            filtered += 1;
        }

        Ok(ConsoleQueryResult {
            total,
            filtered,
            entries: out,
        })
    }

    pub fn matches_since(
        &self,
        after_seq: u64,
        levels: Option<&[ConsoleLevel]>,
        pattern: Option<&str>,
        use_regex: bool,
    ) -> Result<Option<ConsoleEntry>, String> {
        let matcher = TextMatcher::compile(pattern, use_regex)?;
        for entry in &self.entries {
            if entry.seq <= after_seq {
                continue;
            }
            if entry_matches(entry, levels, &matcher) {
                return Ok(Some(entry.clone()));
            }
        }
        Ok(None)
    }
}

enum TextMatcher {
    Any,
    SubstringLower(String),
    Regex(regex_lite::Regex),
}

impl TextMatcher {
    fn compile(pattern: Option<&str>, use_regex: bool) -> Result<Self, String> {
        let Some(pat) = pattern else {
            return Ok(Self::Any);
        };
        if pat.is_empty() {
            return Ok(Self::Any);
        }
        if use_regex {
            let re = regex_lite::Regex::new(pat)
                .map_err(|err| format!("invalid regex pattern '{pat}': {err}"))?;
            Ok(Self::Regex(re))
        } else {
            Ok(Self::SubstringLower(pat.to_ascii_lowercase()))
        }
    }

    fn is_match(&self, text: &str) -> bool {
        match self {
            Self::Any => true,
            Self::SubstringLower(needle) => text.to_ascii_lowercase().contains(needle),
            Self::Regex(re) => re.is_match(text),
        }
    }
}

fn entry_matches(
    entry: &ConsoleEntry,
    levels: Option<&[ConsoleLevel]>,
    matcher: &TextMatcher,
) -> bool {
    if let Some(allowed) = levels
        && !allowed.is_empty()
        && !allowed.contains(&entry.level)
    {
        return false;
    }
    if matcher.is_match(&entry.message) {
        return true;
    }
    if let Some(stack) = &entry.stack_trace {
        return matcher.is_match(stack);
    }
    false
}

fn looks_like_stack_frame(line: &str) -> bool {
    let trimmed_end = line.trim_end_matches('\r');
    if trimmed_end.starts_with("   at ")
        || trimmed_end.starts_with("  at ")
        || trimmed_end.starts_with("\tat ")
    {
        return true;
    }
    let trimmed = trimmed_end.trim_start();
    if trimmed.contains(" (at ") && trimmed.ends_with(')') {
        return true;
    }
    false
}

fn split_message_and_stack_trace(text: &str) -> (String, Option<String>) {
    let normalized = text.replace("\r\n", "\n");
    let mut offset = 0usize;

    for (line_idx, raw_line) in normalized.split('\n').enumerate() {
        if line_idx > 0 && looks_like_stack_frame(raw_line) {
            let message = normalized[..offset].trim_end_matches('\n').to_string();
            let stack = normalized[offset..].trim_end_matches('\n').to_string();
            if !stack.is_empty() {
                return (message, Some(stack));
            }
            break;
        }
        offset += raw_line.len() + 1;
    }

    (normalized.trim_end_matches('\n').to_string(), None)
}

#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct CompileDiagnostic {
    pub file: String,
    pub line: i32,
    pub column: i32,
    pub severity: String,
    pub code: String,
    pub message: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CompileState {
    pub status: String,
    pub error_count: usize,
    pub warning_count: usize,
    pub diagnostics: Vec<CompileDiagnostic>,
    pub last_duration_ms: u64,
}

impl Default for CompileState {
    fn default() -> Self {
        Self {
            status: "idle".to_string(),
            error_count: 0,
            warning_count: 0,
            diagnostics: Vec::new(),
            last_duration_ms: 0,
        }
    }
}

/// Single entry in the Unity Editor stage navigation breadcrumb trail (`MainStage > Prefab > Nested`).
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StageBreadcrumb {
    pub name: String,
    pub asset_path: String,
    pub is_prefab: bool,
    pub is_read_only: bool,
    pub is_in_context: bool,
    pub is_dirty: bool,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StatusSnapshot {
    pub phase: SessionPhase,
    pub mode: String,
    pub is_playing: bool,
    pub is_paused: bool,
    pub session_generation: u64,
    pub project_path: String,
    pub unity_version: String,
    pub viewport_width: u32,
    pub viewport_height: u32,
    pub headless: bool,
    pub compile: CompileState,
    pub console: ConsoleCounts,
    pub open_scenes: serde_json::Value,
    pub undo: serde_json::Value,
    pub editor_camera: serde_json::Value,
    pub selected_ids: Vec<String>,
    pub active_selection_id: Option<String>,
    pub editor_tool: String,
    pub pivot_space: String,
    #[serde(default)]
    pub prefab_stage_asset_path: Option<String>,
    #[serde(default)]
    pub prefab_stage_read_only: bool,
    #[serde(default)]
    pub prefab_stage_dirty: bool,
    #[serde(default)]
    pub prefab_stage_in_context: bool,
    #[serde(default)]
    pub prefab_stage_context_mode: u8,
    #[serde(default)]
    pub prefab_stage_auto_save: bool,
    #[serde(default)]
    pub prefab_stage_show_overrides: bool,
    #[serde(default)]
    pub stage_breadcrumbs: Vec<StageBreadcrumb>,
    pub http_url: Option<String>,
    pub stdio_active: bool,
}

impl Default for StatusSnapshot {
    fn default() -> Self {
        Self {
            phase: SessionPhase::Starting,
            mode: SessionPhase::Starting.as_str().to_string(),
            is_playing: false,
            is_paused: false,
            session_generation: 0,
            project_path: String::new(),
            unity_version: String::new(),
            viewport_width: 0,
            viewport_height: 0,
            headless: false,
            compile: CompileState::default(),
            console: ConsoleCounts::default(),
            open_scenes: serde_json::Value::Array(Vec::new()),
            undo: serde_json::Value::Null,
            editor_camera: serde_json::Value::Null,
            selected_ids: Vec::new(),
            active_selection_id: None,
            editor_tool: "move".to_string(),
            pivot_space: "local".to_string(),
            prefab_stage_asset_path: None,
            prefab_stage_read_only: false,
            prefab_stage_dirty: false,
            prefab_stage_in_context: false,
            prefab_stage_context_mode: 1,
            prefab_stage_auto_save: true,
            prefab_stage_show_overrides: false,
            stage_breadcrumbs: Vec::new(),
            http_url: None,
            stdio_active: false,
        }
    }
}

pub struct SharedState {
    snapshot: RwLock<StatusSnapshot>,
    console: Mutex<ConsoleBuffer>,
    shutdown_requested: AtomicBool,
    phase_lock: Mutex<SessionPhase>,
    phase_cv: Condvar,
}

impl Default for SharedState {
    fn default() -> Self {
        Self::new()
    }
}

impl SharedState {
    pub fn new() -> Self {
        Self::with_snapshot(StatusSnapshot::default())
    }

    pub fn with_snapshot(snapshot: StatusSnapshot) -> Self {
        let initial_phase = snapshot.phase;
        Self {
            snapshot: RwLock::new(snapshot),
            console: Mutex::new(ConsoleBuffer::default()),
            shutdown_requested: AtomicBool::new(false),
            phase_lock: Mutex::new(initial_phase),
            phase_cv: Condvar::new(),
        }
    }

    pub fn phase(&self) -> SessionPhase {
        *self.phase_lock.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn set_phase(&self, phase: SessionPhase) {
        {
            let mut snap = self.snapshot.write().unwrap_or_else(|e| e.into_inner());
            snap.phase = phase;
            snap.mode = phase.as_str().to_string();
            match phase {
                SessionPhase::Edit => {
                    snap.is_playing = false;
                    snap.is_paused = false;
                }
                SessionPhase::Play => {
                    snap.is_playing = true;
                    snap.is_paused = false;
                }
                SessionPhase::Paused => {
                    snap.is_playing = true;
                    snap.is_paused = true;
                }
                _ => {}
            }
        }
        {
            let mut guard = self.phase_lock.lock().unwrap_or_else(|e| e.into_inner());
            *guard = phase;
        }
        self.phase_cv.notify_all();
    }

    pub fn update_snapshot<F>(&self, update: F)
    where
        F: FnOnce(&mut StatusSnapshot),
    {
        let new_phase = {
            let mut snap = self.snapshot.write().unwrap_or_else(|e| e.into_inner());
            update(&mut snap);
            snap.console = self.console_counts();
            snap.phase
        };
        let changed = {
            let mut guard = self.phase_lock.lock().unwrap_or_else(|e| e.into_inner());
            if *guard != new_phase {
                *guard = new_phase;
                true
            } else {
                false
            }
        };
        if changed {
            self.phase_cv.notify_all();
        }
    }

    pub fn snapshot(&self) -> StatusSnapshot {
        let mut snap = self
            .snapshot
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .clone();
        snap.console = self.console_counts();
        snap
    }

    pub fn push_log(&self, level: i32, text: &str) -> u64 {
        self.push_log_level(ConsoleLevel::from_unity_log_type(level), text)
    }

    pub fn push_log_level(&self, level: ConsoleLevel, text: &str) -> u64 {
        let mut buf = self.console.lock().unwrap_or_else(|e| e.into_inner());
        buf.push(level, text)
    }

    pub fn console_read(
        &self,
        levels: Option<&[ConsoleLevel]>,
        search: Option<&str>,
        use_regex: bool,
        offset: usize,
        limit: usize,
    ) -> Result<ConsoleQueryResult, String> {
        let buf = self.console.lock().unwrap_or_else(|e| e.into_inner());
        buf.query(levels, search, use_regex, offset, limit)
    }

    pub fn console_clear(&self) -> usize {
        let mut buf = self.console.lock().unwrap_or_else(|e| e.into_inner());
        buf.clear()
    }

    pub fn console_counts(&self) -> ConsoleCounts {
        let buf = self.console.lock().unwrap_or_else(|e| e.into_inner());
        buf.counts()
    }

    pub fn latest_console_seq(&self) -> u64 {
        let buf = self.console.lock().unwrap_or_else(|e| e.into_inner());
        buf.latest_seq()
    }

    pub fn matches_console_since(
        &self,
        after_seq: u64,
        levels: Option<&[ConsoleLevel]>,
        pattern: Option<&str>,
        use_regex: bool,
    ) -> Result<Option<ConsoleEntry>, String> {
        let buf = self.console.lock().unwrap_or_else(|e| e.into_inner());
        buf.matches_since(after_seq, levels, pattern, use_regex)
    }

    /// Waits until [`SharedState::phase`] is no longer busy or `timeout` elapses.
    ///
    /// Returns `Ok(phase)` once the session is in a non-busy phase, or `Err(phase)`
    /// with the still-busy phase on timeout.
    pub fn wait_until_ready(&self, timeout: Duration) -> Result<SessionPhase, SessionPhase> {
        let deadline = Instant::now() + timeout;
        let mut guard = self.phase_lock.lock().unwrap_or_else(|e| e.into_inner());
        loop {
            if self.is_shutdown_requested() {
                return Ok(SessionPhase::ShuttingDown);
            }
            if !guard.is_busy() {
                return Ok(*guard);
            }
            let now = Instant::now();
            if now >= deadline {
                return Err(*guard);
            }
            let remaining = deadline.saturating_duration_since(now);
            let (next_guard, wait_res) = self
                .phase_cv
                .wait_timeout(guard, remaining)
                .unwrap_or_else(|e| e.into_inner());
            guard = next_guard;
            if wait_res.timed_out() && guard.is_busy() && !self.is_shutdown_requested() {
                return Err(*guard);
            }
        }
    }

    pub fn request_shutdown(&self) {
        self.shutdown_requested.store(true, Ordering::SeqCst);
        self.set_phase(SessionPhase::ShuttingDown);
    }

    pub fn is_shutdown_requested(&self) -> bool {
        self.shutdown_requested.load(Ordering::SeqCst)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{sync::Arc, thread};

    #[test]
    fn session_phase_busy_flags() {
        assert!(SessionPhase::Starting.is_busy());
        assert!(SessionPhase::EnteringPlay.is_busy());
        assert!(SessionPhase::ExitingPlay.is_busy());
        assert!(SessionPhase::Compiling.is_busy());
        assert!(SessionPhase::ReloadingDomain.is_busy());

        assert!(!SessionPhase::Edit.is_busy());
        assert!(!SessionPhase::Play.is_busy());
        assert!(!SessionPhase::Paused.is_busy());
        assert!(!SessionPhase::ShuttingDown.is_busy());
    }

    #[test]
    fn console_level_mapping_and_parsing() {
        assert_eq!(ConsoleLevel::from_unity_log_type(0), ConsoleLevel::Error);
        assert_eq!(ConsoleLevel::from_unity_log_type(1), ConsoleLevel::Assert);
        assert_eq!(ConsoleLevel::from_unity_log_type(2), ConsoleLevel::Warning);
        assert_eq!(ConsoleLevel::from_unity_log_type(3), ConsoleLevel::Log);
        assert_eq!(
            ConsoleLevel::from_unity_log_type(4),
            ConsoleLevel::Exception
        );
        assert_eq!(ConsoleLevel::from_unity_log_type(99), ConsoleLevel::Log);

        assert_eq!(ConsoleLevel::parse("ERROR"), Some(ConsoleLevel::Error));
        assert_eq!(ConsoleLevel::parse("Warn"), Some(ConsoleLevel::Warning));
        assert_eq!(ConsoleLevel::parse("log"), Some(ConsoleLevel::Log));
        assert_eq!(ConsoleLevel::parse("Assert"), Some(ConsoleLevel::Assert));
        assert_eq!(
            ConsoleLevel::parse("exception"),
            Some(ConsoleLevel::Exception)
        );
        assert_eq!(ConsoleLevel::parse("nope"), None);
    }

    #[test]
    fn console_buffer_ring_query_regex_and_stack_split() {
        let mut buf = ConsoleBuffer::new(3);
        let s1 = buf.push(ConsoleLevel::Log, "first message");
        let s2 = buf.push(
            ConsoleLevel::Warning,
            "Shader warning\n  at Renderer.Draw() in Assets/Render.cs:42",
        );
        let s3 = buf.push(
            ConsoleLevel::Error,
            "NullReferenceException\nPlayer:Update () (at Assets/Player.cs:10)",
        );
        let s4 = buf.push(ConsoleLevel::Exception, "Unhandled boom 123");

        assert_eq!((s1, s2, s3, s4), (1, 2, 3, 4));
        assert_eq!(buf.latest_seq(), 4);

        let counts = buf.counts();
        assert_eq!(counts.total, 3);
        assert_eq!(counts.logs, 0);
        assert_eq!(counts.warnings, 1);
        assert_eq!(counts.errors, 1);
        assert_eq!(counts.exceptions, 1);

        let all = buf.query(None, None, false, 0, 10).unwrap();
        assert_eq!(all.total, 3);
        assert_eq!(all.filtered, 3);
        assert_eq!(all.entries[0].seq, 2);
        assert_eq!(all.entries[0].message, "Shader warning");
        assert!(
            all.entries[0]
                .stack_trace
                .as_deref()
                .unwrap()
                .contains("Renderer.Draw")
        );
        assert_eq!(all.entries[1].message, "NullReferenceException");
        assert!(
            all.entries[1]
                .stack_trace
                .as_deref()
                .unwrap()
                .contains("Assets/Player.cs:10")
        );

        let re_res = buf
            .query(
                Some(&[ConsoleLevel::Exception]),
                Some(r"boom\s+\d+"),
                true,
                0,
                10,
            )
            .unwrap();
        assert_eq!(re_res.filtered, 1);
        assert_eq!(re_res.entries[0].seq, 4);

        assert!(buf.query(None, Some("[invalid"), true, 0, 10).is_err());

        let found = buf
            .matches_since(2, Some(&[ConsoleLevel::Error]), Some("player.cs"), false)
            .unwrap()
            .unwrap();
        assert_eq!(found.seq, 3);

        assert_eq!(buf.clear(), 3);
        assert_eq!(buf.counts().total, 0);
        assert_eq!(buf.latest_seq(), 4);
    }

    #[test]
    fn shared_state_wait_until_ready_wakes_on_phase_transition() {
        let state = Arc::new(SharedState::new());
        assert_eq!(state.phase(), SessionPhase::Starting);

        let timed_out = state.wait_until_ready(Duration::from_millis(20));
        assert_eq!(timed_out, Err(SessionPhase::Starting));

        let worker_state = Arc::clone(&state);
        let handle = thread::spawn(move || {
            thread::sleep(Duration::from_millis(25));
            worker_state.set_phase(SessionPhase::Edit);
        });

        let ready = state.wait_until_ready(Duration::from_secs(2));
        handle.join().unwrap();
        assert_eq!(ready, Ok(SessionPhase::Edit));

        let snap = state.snapshot();
        assert_eq!(snap.phase, SessionPhase::Edit);
        assert!(!snap.is_playing);
    }
}
