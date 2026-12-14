use crate::{
    facade::{
        META_TOOL_CALL, META_TOOL_SEARCH, McpToolsMode, is_domain_tool, is_registered_tool,
        resolve_domain_call, search_tools, tools_for_mode, translate_batch_execute_arguments,
    },
    state::{ConsoleLevel, SessionPhase, SharedState},
    tools::{default_timeout_ms_for_tool, is_immediate_tool},
};
use base64::Engine as _;
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use std::{
    sync::{
        Arc,
        atomic::{AtomicBool, AtomicU64, Ordering},
        mpsc::{self, RecvTimeoutError, Sender, SyncSender},
    },
    time::{Duration, Instant},
};

pub const PARSE_ERROR: i64 = -32700;
pub const INVALID_REQUEST: i64 = -32600;
pub const METHOD_NOT_FOUND: i64 = -32601;
pub const INVALID_PARAMS: i64 = -32602;
pub const INTERNAL_ERROR: i64 = -32603;

pub const SUPPORTED_PROTOCOL_VERSIONS: &[&str] = &["2025-03-26", "2024-11-05"];
pub const DEFAULT_PROTOCOL_VERSION: &str = "2025-03-26";

pub const RESOURCE_SESSION_STATUS: &str = "unbound://session/status";
pub const RESOURCE_SCENE_HIERARCHY: &str = "unbound://scene/hierarchy";
pub const RESOURCE_CONSOLE_LOGS: &str = "unbound://console/logs";

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct JsonRpcRequest {
    pub jsonrpc: String,
    #[serde(default)]
    pub id: Option<Value>,
    pub method: String,
    #[serde(default)]
    pub params: Option<Value>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct JsonRpcError {
    pub code: i64,
    pub message: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub data: Option<Value>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct JsonRpcResponse {
    pub jsonrpc: String,
    pub id: Value,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub result: Option<Value>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub error: Option<JsonRpcError>,
}

impl JsonRpcResponse {
    pub fn ok(id: Value, result: Value) -> Self {
        Self {
            jsonrpc: "2.0".to_string(),
            id,
            result: Some(result),
            error: None,
        }
    }

    pub fn err(id: Value, code: i64, message: impl Into<String>, data: Option<Value>) -> Self {
        Self {
            jsonrpc: "2.0".to_string(),
            id,
            result: None,
            error: Some(JsonRpcError {
                code,
                message: message.into(),
                data,
            }),
        }
    }
}

#[derive(Clone, Debug)]
pub enum ToolOutput {
    Json(Value),
    Image {
        mime_type: String,
        data_base64: String,
        metadata: Value,
    },
    Error {
        code: String,
        message: String,
        stack_trace: Option<String>,
        phase: String,
        details: Option<Value>,
    },
}

impl ToolOutput {
    pub fn json(value: Value) -> Self {
        Self::Json(value)
    }

    pub fn image_bytes(mime_type: impl Into<String>, bytes: &[u8], metadata: Value) -> Self {
        Self::Image {
            mime_type: mime_type.into(),
            data_base64: base64::engine::general_purpose::STANDARD.encode(bytes),
            metadata,
        }
    }

    pub fn error(code: impl Into<String>, message: impl Into<String>, phase: SessionPhase) -> Self {
        Self::Error {
            code: code.into(),
            message: message.into(),
            stack_trace: None,
            phase: phase.as_str().to_string(),
            details: None,
        }
    }

    pub fn to_mcp_result(&self) -> Value {
        match self {
            Self::Json(value) => {
                let text = serde_json::to_string(value).unwrap_or_else(|_| "null".to_string());
                json!({
                    "content": [{
                        "type": "text",
                        "text": text,
                    }],
                    "isError": false,
                })
            }
            Self::Image {
                mime_type,
                data_base64,
                metadata,
            } => {
                let meta_text =
                    serde_json::to_string(metadata).unwrap_or_else(|_| "{}".to_string());
                json!({
                    "content": [
                        {
                            "type": "image",
                            "mimeType": mime_type,
                            "data": data_base64,
                        },
                        {
                            "type": "text",
                            "text": meta_text,
                        }
                    ],
                    "isError": false,
                })
            }
            Self::Error {
                code,
                message,
                stack_trace,
                phase,
                details,
            } => {
                let mut err_obj = Map::new();
                err_obj.insert("code".to_string(), Value::String(code.clone()));
                err_obj.insert("message".to_string(), Value::String(message.clone()));
                err_obj.insert("phase".to_string(), Value::String(phase.clone()));
                if let Some(trace) = stack_trace {
                    err_obj.insert("stackTrace".to_string(), Value::String(trace.clone()));
                }
                if let Some(extra) = details {
                    err_obj.insert("details".to_string(), extra.clone());
                }
                let text = serde_json::to_string(&Value::Object(err_obj))
                    .unwrap_or_else(|_| "{}".to_string());
                json!({
                    "content": [{
                        "type": "text",
                        "text": text,
                    }],
                    "isError": true,
                })
            }
        }
    }
}

pub struct McpCommand {
    pub tool: String,
    pub arguments: Value,
    pub reply: SyncSender<ToolOutput>,
}

impl McpCommand {
    pub fn send_result(self, output: ToolOutput) {
        let _ = self.reply.send(output);
    }
}

pub struct Router {
    shared: Arc<SharedState>,
    cmd_tx: Sender<McpCommand>,
    tools_mode: McpToolsMode,
    initialize_seen: AtomicBool,
    initialized: AtomicBool,
    cancelled_notifications: AtomicU64,
}

impl Router {
    pub fn new(shared: Arc<SharedState>, cmd_tx: Sender<McpCommand>) -> Self {
        Self::with_tools_mode(shared, cmd_tx, McpToolsMode::Compact)
    }

    pub fn with_tools_mode(
        shared: Arc<SharedState>,
        cmd_tx: Sender<McpCommand>,
        tools_mode: McpToolsMode,
    ) -> Self {
        Self {
            shared,
            cmd_tx,
            tools_mode,
            initialize_seen: AtomicBool::new(false),
            initialized: AtomicBool::new(false),
            cancelled_notifications: AtomicU64::new(0),
        }
    }

    pub fn tools_mode(&self) -> McpToolsMode {
        self.tools_mode
    }

    pub fn shared(&self) -> &Arc<SharedState> {
        &self.shared
    }

    /// Returns `true` once an `initialize` request has been processed.
    pub fn has_initialize_request(&self) -> bool {
        self.initialize_seen.load(Ordering::Acquire)
    }

    /// Returns `true` once the client's `notifications/initialized` notification has been handled.
    pub fn is_initialized(&self) -> bool {
        self.initialized.load(Ordering::Acquire)
    }

    /// Number of `notifications/cancelled` notifications processed by this router.
    pub fn cancelled_notification_count(&self) -> u64 {
        self.cancelled_notifications.load(Ordering::Relaxed)
    }

    /// Parses and dispatches a JSON-RPC 2.0 payload (single object or batch array).
    ///
    /// Returns `None` when every message in the payload is a notification.
    pub fn handle_message(&self, raw: &str) -> Option<String> {
        let value = match serde_json::from_str::<Value>(raw) {
            Ok(v) => v,
            Err(err) => {
                let resp = JsonRpcResponse::err(
                    Value::Null,
                    PARSE_ERROR,
                    format!("Parse error: {err}"),
                    None,
                );
                return serde_json::to_string(&resp).ok();
            }
        };
        let response = self.handle_value(value)?;
        serde_json::to_string(&response).ok()
    }

    pub fn handle_value(&self, value: Value) -> Option<Value> {
        match value {
            Value::Array(items) => {
                if items.is_empty() {
                    let resp = JsonRpcResponse::err(
                        Value::Null,
                        INVALID_REQUEST,
                        "Empty JSON-RPC batch",
                        None,
                    );
                    return serde_json::to_value(resp).ok();
                }
                let mut responses = Vec::new();
                for item in items {
                    if let Some(resp) = self.handle_single_value(item)
                        && let Ok(val) = serde_json::to_value(resp)
                    {
                        responses.push(val);
                    }
                }
                if responses.is_empty() {
                    None
                } else {
                    Some(Value::Array(responses))
                }
            }
            other => self
                .handle_single_value(other)
                .and_then(|resp| serde_json::to_value(resp).ok()),
        }
    }

    fn handle_single_value(&self, value: Value) -> Option<JsonRpcResponse> {
        let has_id_member = value.as_object().is_some_and(|obj| obj.contains_key("id"));
        let fallback_id = value.get("id").cloned().unwrap_or(Value::Null);
        let mut req = match serde_json::from_value::<JsonRpcRequest>(value) {
            Ok(req) => req,
            Err(err) => {
                return Some(JsonRpcResponse::err(
                    fallback_id,
                    INVALID_REQUEST,
                    format!("Invalid JSON-RPC request: {err}"),
                    None,
                ));
            }
        };
        // Distinguish JSON-RPC notifications (absent `id` member) from requests with explicit
        // `"id": null`, which serde otherwise collapses into `Option::None`.
        if has_id_member && req.id.is_none() {
            req.id = Some(Value::Null);
        }
        self.handle_request(req)
    }

    pub fn handle_request(&self, req: JsonRpcRequest) -> Option<JsonRpcResponse> {
        if req.jsonrpc != "2.0" {
            return Some(JsonRpcResponse::err(
                req.id.unwrap_or(Value::Null),
                INVALID_REQUEST,
                format!("Unsupported jsonrpc version '{}'", req.jsonrpc),
                None,
            ));
        }

        // JSON-RPC 2.0 notifications omit `id`: dispatch their side effects before requiring
        // `id`, and return `None` so no JSON-RPC response body is emitted (HTTP returns 202).
        let Some(id) = req.id else {
            self.handle_notification(&req.method, req.params);
            return None;
        };

        match req.method.as_str() {
            "initialize" => Some(self.handle_initialize(id, req.params)),
            "notifications/initialized" => {
                self.handle_notification("notifications/initialized", req.params);
                Some(JsonRpcResponse::ok(id, json!({})))
            }
            "ping" => Some(JsonRpcResponse::ok(id, json!({}))),
            "tools/list" => Some(JsonRpcResponse::ok(
                id,
                json!({ "tools": tools_for_mode(self.tools_mode) }),
            )),
            "tools/call" => Some(self.handle_tools_call(id, req.params)),
            "resources/list" => Some(self.handle_resources_list(id)),
            "resources/read" => Some(self.handle_resources_read(id, req.params)),
            other => Some(JsonRpcResponse::err(
                id,
                METHOD_NOT_FOUND,
                format!("Method not found: {other}"),
                None,
            )),
        }
    }

    fn handle_notification(&self, method: &str, params: Option<Value>) {
        match method {
            "notifications/initialized" => {
                self.initialized.store(true, Ordering::Release);
                tracing::debug!("MCP session transitioned to initialized");
            }
            "notifications/cancelled" => {
                let request_id = params.as_ref().and_then(|p| p.get("requestId"));
                let reason = params
                    .as_ref()
                    .and_then(|p| p.get("reason"))
                    .and_then(Value::as_str);
                self.cancelled_notifications.fetch_add(1, Ordering::Relaxed);
                tracing::debug!(
                    ?request_id,
                    ?reason,
                    "MCP client sent notifications/cancelled"
                );
            }
            other => {
                tracing::trace!("Ignoring unhandled JSON-RPC notification '{other}'");
            }
        }
    }

    fn handle_initialize(&self, id: Value, params: Option<Value>) -> JsonRpcResponse {
        self.initialize_seen.store(true, Ordering::Release);
        let requested = params
            .as_ref()
            .and_then(|p| p.get("protocolVersion"))
            .and_then(Value::as_str);
        let protocol_version = match requested {
            Some(v) if SUPPORTED_PROTOCOL_VERSIONS.contains(&v) => v,
            _ => DEFAULT_PROTOCOL_VERSION,
        };
        JsonRpcResponse::ok(
            id,
            json!({
                "protocolVersion": protocol_version,
                "capabilities": {
                    "tools": { "listChanged": false },
                    "resources": { "listChanged": false }
                },
                "serverInfo": {
                    "name": "unbound-edit",
                    "version": env!("CARGO_PKG_VERSION")
                }
            }),
        )
    }

    fn handle_tools_call(&self, id: Value, params: Option<Value>) -> JsonRpcResponse {
        let Some(params_obj) = params.as_ref().and_then(Value::as_object) else {
            return JsonRpcResponse::err(
                id,
                INVALID_PARAMS,
                "tools/call requires an object params payload",
                None,
            );
        };

        let Some(name) = params_obj.get("name").and_then(Value::as_str) else {
            return JsonRpcResponse::err(
                id,
                INVALID_PARAMS,
                "tools/call requires string 'name'",
                None,
            );
        };

        if !is_registered_tool(name) {
            return JsonRpcResponse::err(id, INVALID_PARAMS, format!("Unknown tool: {name}"), None);
        }

        let arguments = params_obj
            .get("arguments")
            .cloned()
            .unwrap_or_else(|| json!({}));

        let output = self.dispatch_tool(name, arguments);

        JsonRpcResponse::ok(id, output.to_mcp_result())
    }

    fn dispatch_tool(&self, name: &str, arguments: Value) -> ToolOutput {
        if name == META_TOOL_SEARCH {
            return match search_tools(&arguments) {
                Ok(v) => ToolOutput::Json(v),
                Err(msg) => ToolOutput::error("invalid_argument", msg, self.shared.phase()),
            };
        }
        if name == META_TOOL_CALL {
            return self.dispatch_meta_tool_call(arguments);
        }
        self.dispatch_resolved_tool(name, arguments)
    }

    fn dispatch_meta_tool_call(&self, arguments: Value) -> ToolOutput {
        let phase = self.shared.phase();
        let Some(obj) = arguments.as_object() else {
            return ToolOutput::error(
                "invalid_argument",
                "tool_call requires a JSON object arguments payload",
                phase,
            );
        };

        let unexpected: Vec<&str> = obj
            .keys()
            .map(String::as_str)
            .filter(|k| !matches!(*k, "name" | "arguments"))
            .collect();
        if !unexpected.is_empty() {
            return ToolOutput::error(
                "invalid_argument",
                format!(
                    "Unknown parameter(s) [{}] for 'tool_call'; pass target tool parameters inside 'arguments'.",
                    unexpected.join(", ")
                ),
                phase,
            );
        }

        let Some(target_name) = obj
            .get("name")
            .and_then(Value::as_str)
            .filter(|s| !s.is_empty())
        else {
            return ToolOutput::error(
                "invalid_argument",
                "tool_call requires a non-empty string 'name'",
                phase,
            );
        };

        if target_name == META_TOOL_CALL {
            return ToolOutput::error(
                "recursive_tool_call",
                "Recursive 'tool_call' invocations are not allowed.",
                phase,
            );
        }

        if !is_registered_tool(target_name) {
            return ToolOutput::error(
                "unknown_tool",
                format!(
                    "Unknown tool: {target_name}. Use 'tool_search' to discover available tools."
                ),
                phase,
            );
        }

        let target_args = match obj.get("arguments") {
            None | Some(Value::Null) => json!({}),
            Some(Value::Object(map)) => Value::Object(map.clone()),
            Some(_) => {
                return ToolOutput::error(
                    "invalid_argument",
                    "Parameter 'arguments' for 'tool_call' must be a JSON object.",
                    phase,
                );
            }
        };

        if target_name == META_TOOL_SEARCH {
            return match search_tools(&target_args) {
                Ok(v) => ToolOutput::Json(v),
                Err(msg) => ToolOutput::error("invalid_argument", msg, self.shared.phase()),
            };
        }

        self.dispatch_resolved_tool(target_name, target_args)
    }

    fn dispatch_resolved_tool(&self, name: &str, arguments: Value) -> ToolOutput {
        let (resolved_name, resolved_args) = if is_domain_tool(name) {
            match resolve_domain_call(name, arguments) {
                Ok((target, forwarded)) => (target, forwarded),
                Err(msg) => {
                    return ToolOutput::error("invalid_argument", msg, self.shared.phase());
                }
            }
        } else {
            (name, arguments)
        };

        if resolved_name == "batch_execute" {
            let translated = match translate_batch_execute_arguments(resolved_args) {
                Ok(v) => v,
                Err(err) => {
                    return ToolOutput::Error {
                        code: err.code.to_string(),
                        message: err.message,
                        stack_trace: None,
                        phase: self.shared.phase().as_str().to_string(),
                        details: Some(json!({ "index": err.index, "tool": err.tool })),
                    };
                }
            };
            return self.dispatch_main_thread_tool("batch_execute", translated);
        }

        if is_immediate_tool(resolved_name) {
            self.dispatch_immediate_tool(resolved_name, &resolved_args)
        } else {
            self.dispatch_main_thread_tool(resolved_name, resolved_args)
        }
    }

    fn dispatch_immediate_tool(&self, name: &str, arguments: &Value) -> ToolOutput {
        match name {
            "session_status" => {
                let snapshot = self.shared.snapshot();
                match serde_json::to_value(snapshot) {
                    Ok(v) => ToolOutput::Json(v),
                    Err(err) => ToolOutput::error(
                        "serialization_error",
                        format!("Failed to serialize status snapshot: {err}"),
                        self.shared.phase(),
                    ),
                }
            }
            "console_read" => self.handle_console_read(arguments),
            "console_clear" => {
                let cleared = self.shared.console_clear();
                ToolOutput::Json(json!({ "cleared": cleared }))
            }
            _ => ToolOutput::error(
                "unknown_tool",
                format!("Unhandled immediate tool: {name}"),
                self.shared.phase(),
            ),
        }
    }

    fn handle_console_read(&self, arguments: &Value) -> ToolOutput {
        let levels = match parse_levels_arg(arguments.get("levels")) {
            Ok(levels) => levels,
            Err(msg) => {
                return ToolOutput::error("invalid_argument", msg, self.shared.phase());
            }
        };

        let search = arguments.get("search").and_then(Value::as_str);
        let use_regex = arguments
            .get("regex")
            .or_else(|| arguments.get("useRegex"))
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let offset = arguments.get("offset").and_then(Value::as_u64).unwrap_or(0) as usize;
        let limit = arguments
            .get("limit")
            .and_then(Value::as_u64)
            .unwrap_or(200) as usize;

        match self
            .shared
            .console_read(levels.as_deref(), search, use_regex, offset, limit)
        {
            Ok(result) => match serde_json::to_value(result) {
                Ok(v) => ToolOutput::Json(v),
                Err(err) => ToolOutput::error(
                    "serialization_error",
                    format!("Failed to serialize console result: {err}"),
                    self.shared.phase(),
                ),
            },
            Err(err) => ToolOutput::error("invalid_regex", err, self.shared.phase()),
        }
    }

    fn dispatch_main_thread_tool(&self, name: &str, arguments: Value) -> ToolOutput {
        let wait = arguments
            .get("wait")
            .and_then(Value::as_bool)
            .unwrap_or(true);
        let env_timeout_ms = std::env::var("UNBOUND_MCP_TIMEOUT_MS")
            .ok()
            .and_then(|v| v.trim().parse::<u64>().ok())
            .filter(|&ms| ms > 0);
        let timeout_ms = resolve_tool_timeout_ms(name, &arguments, env_timeout_ms);
        let total_timeout = Duration::from_millis(timeout_ms);
        let started = Instant::now();

        let current_phase = self.shared.phase();
        if current_phase == SessionPhase::ShuttingDown || self.shared.is_shutdown_requested() {
            return ToolOutput::error(
                "shutting_down",
                "Session is shutting down",
                SessionPhase::ShuttingDown,
            );
        }

        if current_phase.is_busy() {
            if !wait {
                return ToolOutput::error(
                    "busy",
                    format!("Session is busy in phase '{}'", current_phase.as_str()),
                    current_phase,
                );
            }
            match self.shared.wait_until_ready(total_timeout) {
                Ok(SessionPhase::ShuttingDown) => {
                    return ToolOutput::error(
                        "shutting_down",
                        "Session shut down while waiting for busy phase to complete",
                        SessionPhase::ShuttingDown,
                    );
                }
                Ok(_) => {}
                Err(busy_phase) => {
                    return ToolOutput::error(
                        "timeout",
                        format!(
                            "Timed out after {}ms waiting for phase '{}' to complete",
                            timeout_ms,
                            busy_phase.as_str()
                        ),
                        busy_phase,
                    );
                }
            }
        }

        let remaining = total_timeout.saturating_sub(started.elapsed());
        if remaining.is_zero() {
            return ToolOutput::error(
                "timeout",
                format!("Timed out after {timeout_ms}ms before dispatching tool '{name}'"),
                self.shared.phase(),
            );
        }
        let (reply_tx, reply_rx) = mpsc::sync_channel(1);
        let cmd = McpCommand {
            tool: name.to_string(),
            arguments,
            reply: reply_tx,
        };

        if self.cmd_tx.send(cmd).is_err() {
            return ToolOutput::error(
                "disconnected",
                "Main thread command queue is closed",
                self.shared.phase(),
            );
        }

        match reply_rx.recv_timeout(remaining) {
            Ok(output) => output,
            Err(RecvTimeoutError::Timeout) => ToolOutput::error(
                "timeout",
                format!("Timed out after {timeout_ms}ms waiting for tool '{name}' to complete"),
                self.shared.phase(),
            ),
            Err(RecvTimeoutError::Disconnected) => ToolOutput::error(
                "disconnected",
                format!("Tool '{name}' command was dropped before sending a result"),
                self.shared.phase(),
            ),
        }
    }

    fn handle_resources_list(&self, id: Value) -> JsonRpcResponse {
        JsonRpcResponse::ok(
            id,
            json!({
                "resources": [
                    {
                        "uri": RESOURCE_SESSION_STATUS,
                        "name": "Session Status",
                        "description": "Current Unbound edit session phase, compilation diagnostics, console counts, and open scenes.",
                        "mimeType": "application/json"
                    },
                    {
                        "uri": RESOURCE_SCENE_HIERARCHY,
                        "name": "Scene Hierarchy",
                        "description": "Current GameObject hierarchy across loaded scenes.",
                        "mimeType": "application/json"
                    },
                    {
                        "uri": RESOURCE_CONSOLE_LOGS,
                        "name": "Console Logs",
                        "description": "Recent buffered Unity console log entries.",
                        "mimeType": "application/json"
                    }
                ]
            }),
        )
    }

    fn handle_resources_read(&self, id: Value, params: Option<Value>) -> JsonRpcResponse {
        let Some(uri) = params
            .as_ref()
            .and_then(|p| p.get("uri"))
            .and_then(Value::as_str)
        else {
            return JsonRpcResponse::err(
                id,
                INVALID_PARAMS,
                "resources/read requires string 'uri'",
                None,
            );
        };

        match uri {
            RESOURCE_SESSION_STATUS => {
                let text = serde_json::to_string(&self.shared.snapshot())
                    .unwrap_or_else(|_| "{}".to_string());
                JsonRpcResponse::ok(
                    id,
                    json!({
                        "contents": [{
                            "uri": uri,
                            "mimeType": "application/json",
                            "text": text
                        }]
                    }),
                )
            }
            RESOURCE_CONSOLE_LOGS => {
                let logs = self
                    .shared
                    .console_read(None, None, false, 0, 500)
                    .unwrap_or_default();
                let text = serde_json::to_string(&logs).unwrap_or_else(|_| "{}".to_string());
                JsonRpcResponse::ok(
                    id,
                    json!({
                        "contents": [{
                            "uri": uri,
                            "mimeType": "application/json",
                            "text": text
                        }]
                    }),
                )
            }
            RESOURCE_SCENE_HIERARCHY => {
                match self.dispatch_main_thread_tool("scene_hierarchy", json!({})) {
                    ToolOutput::Json(val) => {
                        let text = serde_json::to_string(&val).unwrap_or_else(|_| "{}".to_string());
                        JsonRpcResponse::ok(
                            id,
                            json!({
                                "contents": [{
                                    "uri": uri,
                                    "mimeType": "application/json",
                                    "text": text
                                }]
                            }),
                        )
                    }
                    ToolOutput::Error {
                        code,
                        message,
                        phase,
                        details,
                        ..
                    } => JsonRpcResponse::err(
                        id,
                        INTERNAL_ERROR,
                        message,
                        Some(json!({ "code": code, "phase": phase, "details": details })),
                    ),
                    ToolOutput::Image { metadata, .. } => {
                        let text =
                            serde_json::to_string(&metadata).unwrap_or_else(|_| "{}".to_string());
                        JsonRpcResponse::ok(
                            id,
                            json!({
                                "contents": [{
                                    "uri": uri,
                                    "mimeType": "application/json",
                                    "text": text
                                }]
                            }),
                        )
                    }
                }
            }
            _ => JsonRpcResponse::err(
                id,
                INVALID_PARAMS,
                format!("Unknown resource URI: {uri}"),
                None,
            ),
        }
    }
}

fn parse_levels_arg(val: Option<&Value>) -> Result<Option<Vec<ConsoleLevel>>, String> {
    let Some(val) = val else {
        return Ok(None);
    };
    if val.is_null() {
        return Ok(None);
    }
    if let Some(arr) = val.as_array() {
        let mut out = Vec::with_capacity(arr.len());
        for item in arr {
            let Some(s) = item.as_str() else {
                return Err("levels entries must be strings".to_string());
            };
            let level =
                ConsoleLevel::parse(s).ok_or_else(|| format!("invalid console level '{s}'"))?;
            out.push(level);
        }
        return Ok(Some(out));
    }
    if let Some(s) = val.as_str() {
        let mut out = Vec::new();
        for part in s.split(',').filter(|p| !p.trim().is_empty()) {
            let level = ConsoleLevel::parse(part)
                .ok_or_else(|| format!("invalid console level '{part}'"))?;
            out.push(level);
        }
        return Ok(Some(out));
    }
    Err("'levels' must be an array of level names".to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::thread;

    fn test_router() -> (Arc<SharedState>, Arc<Router>, mpsc::Receiver<McpCommand>) {
        let shared = Arc::new(SharedState::new());
        let (tx, rx) = mpsc::channel();
        let router = Arc::new(Router::new(Arc::clone(&shared), tx));
        (shared, router, rx)
    }

    #[test]
    fn initialize_ping_and_notification_handling() {
        let (_shared, router, _rx) = test_router();
        assert!(!router.has_initialize_request());
        assert!(!router.is_initialized());

        let init = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}"#,
            )
            .unwrap();
        let init_val: Value = serde_json::from_str(&init).unwrap();
        assert_eq!(init_val["result"]["protocolVersion"], "2024-11-05");
        assert_eq!(init_val["result"]["serverInfo"]["name"], "unbound-edit");
        assert!(router.has_initialize_request());
        assert!(
            !router.is_initialized(),
            "initialize alone must not mark server initialized before notifications/initialized"
        );

        let notif =
            router.handle_message(r#"{"jsonrpc":"2.0","method":"notifications/initialized"}"#);
        assert!(notif.is_none());
        assert!(
            router.is_initialized(),
            "notifications/initialized without id must transition router to initialized"
        );

        let cancelled = router.handle_message(
            r#"{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":99,"reason":"user abort"}}"#,
        );
        assert!(cancelled.is_none());
        assert_eq!(router.cancelled_notification_count(), 1);

        // Unknown notification without id must produce no response (never METHOD_NOT_FOUND).
        assert!(
            router
                .handle_message(r#"{"jsonrpc":"2.0","method":"notifications/unknown"}"#)
                .is_none()
        );

        // Explicit `"id": null` is a request, not a notification.
        let null_id_ping = router
            .handle_message(r#"{"jsonrpc":"2.0","id":null,"method":"ping"}"#)
            .unwrap();
        let null_id_val: Value = serde_json::from_str(&null_id_ping).unwrap();
        assert_eq!(null_id_val["id"], Value::Null);
        assert_eq!(null_id_val["result"], json!({}));

        // Wrong jsonrpc version MUST return INVALID_REQUEST both with and without `id`.
        let bad_ver_with_id = router
            .handle_message(r#"{"jsonrpc":"1.0","id":7,"method":"ping"}"#)
            .unwrap();
        let bad_ver_with_id_val: Value = serde_json::from_str(&bad_ver_with_id).unwrap();
        assert_eq!(bad_ver_with_id_val["id"], 7);
        assert_eq!(bad_ver_with_id_val["error"]["code"], INVALID_REQUEST);

        let bad_ver_no_id = router
            .handle_message(r#"{"jsonrpc":"1.0","method":"ping"}"#)
            .unwrap();
        let bad_ver_no_id_val: Value = serde_json::from_str(&bad_ver_no_id).unwrap();
        assert_eq!(bad_ver_no_id_val["id"], Value::Null);
        assert_eq!(bad_ver_no_id_val["error"]["code"], INVALID_REQUEST);

        let ping = router
            .handle_message(r#"{"jsonrpc":"2.0","id":"p1","method":"ping"}"#)
            .unwrap();
        let ping_val: Value = serde_json::from_str(&ping).unwrap();
        assert_eq!(ping_val["id"], "p1");
        assert_eq!(ping_val["result"], json!({}));
    }

    #[test]
    fn batch_notifications_dispatch_side_effects_without_response() {
        let (_shared, router, _rx) = test_router();
        assert!(!router.is_initialized());

        // Batch containing only notifications returns None while applying state transitions.
        let resp = router.handle_message(
            r#"[{"jsonrpc":"2.0","method":"notifications/initialized"},{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":5}}]"#,
        );
        assert!(resp.is_none());
        assert!(router.is_initialized());
        assert_eq!(router.cancelled_notification_count(), 1);
    }

    #[test]
    fn immediate_tools_work_even_during_busy_phase() {
        let (shared, router, _rx) = test_router();
        shared.set_phase(SessionPhase::Compiling);
        shared.push_log(3, "hello world");
        shared.push_log(0, "bad error");

        let status_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"session_status"}}"#,
            )
            .unwrap();
        let status_val: Value = serde_json::from_str(&status_raw).unwrap();
        assert_eq!(status_val["result"]["isError"], false);
        let payload: Value =
            serde_json::from_str(status_val["result"]["content"][0]["text"].as_str().unwrap())
                .unwrap();
        assert_eq!(payload["phase"], "compiling");
        assert_eq!(payload["console"]["total"], 2);
        assert_eq!(payload["console"]["errors"], 1);

        let read_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"console_read","arguments":{"levels":["error"]}}}"#,
            )
            .unwrap();
        let read_val: Value = serde_json::from_str(&read_raw).unwrap();
        let read_payload: Value =
            serde_json::from_str(read_val["result"]["content"][0]["text"].as_str().unwrap())
                .unwrap();
        assert_eq!(read_payload["filtered"], 1);
        assert_eq!(read_payload["entries"][0]["message"], "bad error");

        let clear_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"console_clear"}}"#,
            )
            .unwrap();
        let clear_val: Value = serde_json::from_str(&clear_raw).unwrap();
        let clear_payload: Value =
            serde_json::from_str(clear_val["result"]["content"][0]["text"].as_str().unwrap())
                .unwrap();
        assert_eq!(clear_payload["cleared"], 2);
    }

    #[test]
    fn main_thread_tool_respects_wait_false_and_dispatches_in_order() {
        let (shared, router, rx) = test_router();
        shared.set_phase(SessionPhase::Compiling);

        let busy_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"scene_hierarchy","arguments":{"wait":false}}}"#,
            )
            .unwrap();
        let busy_val: Value = serde_json::from_str(&busy_raw).unwrap();
        assert_eq!(busy_val["result"]["isError"], true);
        let err_payload: Value =
            serde_json::from_str(busy_val["result"]["content"][0]["text"].as_str().unwrap())
                .unwrap();
        assert_eq!(err_payload["code"], "busy");
        assert_eq!(err_payload["phase"], "compiling");

        shared.set_phase(SessionPhase::Edit);

        let worker = thread::spawn(move || {
            let cmd = rx.recv().unwrap();
            assert_eq!(cmd.tool, "screenshot");
            cmd.send_result(ToolOutput::image_bytes(
                "image/png",
                b"pngbytes",
                json!({ "width": 640, "height": 480 }),
            ));
        });

        let shot_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"screenshot","arguments":{"format":"png"}}}"#,
            )
            .unwrap();
        worker.join().unwrap();

        let shot_val: Value = serde_json::from_str(&shot_raw).unwrap();
        assert_eq!(shot_val["result"]["isError"], false);
        assert_eq!(shot_val["result"]["content"][0]["type"], "image");
        assert_eq!(shot_val["result"]["content"][0]["mimeType"], "image/png");
        assert_eq!(shot_val["result"]["content"][0]["data"], "cG5nYnl0ZXM=");
        assert_eq!(shot_val["result"]["content"][1]["type"], "text");
    }

    #[test]
    fn resources_list_and_read() {
        let (shared, router, rx) = test_router();
        shared.set_phase(SessionPhase::Edit);

        let list_raw = router
            .handle_message(r#"{"jsonrpc":"2.0","id":20,"method":"resources/list"}"#)
            .unwrap();
        let list_val: Value = serde_json::from_str(&list_raw).unwrap();
        assert_eq!(list_val["result"]["resources"].as_array().unwrap().len(), 3);

        let status_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":21,"method":"resources/read","params":{"uri":"unbound://session/status"}}"#,
            )
            .unwrap();
        let status_val: Value = serde_json::from_str(&status_raw).unwrap();
        assert_eq!(
            status_val["result"]["contents"][0]["uri"],
            "unbound://session/status"
        );

        let worker = thread::spawn(move || {
            let cmd = rx.recv().unwrap();
            assert_eq!(cmd.tool, "scene_hierarchy");
            cmd.send_result(ToolOutput::Json(json!({ "scenes": ["Main"] })));
        });
        let hier_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":22,"method":"resources/read","params":{"uri":"unbound://scene/hierarchy"}}"#,
            )
            .unwrap();
        worker.join().unwrap();
        let hier_val: Value = serde_json::from_str(&hier_raw).unwrap();
        assert!(
            hier_val["result"]["contents"][0]["text"]
                .as_str()
                .unwrap()
                .contains("Main")
        );
    }

    #[test]
    fn compact_and_full_tools_list_modes() {
        let (_shared, compact_router, _rx) = test_router();
        assert_eq!(compact_router.tools_mode(), McpToolsMode::Compact);

        let compact_raw = compact_router
            .handle_message(r#"{"jsonrpc":"2.0","id":1,"method":"tools/list"}"#)
            .unwrap();
        let compact_val: Value = serde_json::from_str(&compact_raw).unwrap();
        let compact_tools_arr = compact_val["result"]["tools"].as_array().unwrap();
        assert_eq!(compact_tools_arr.len(), 17);
        assert!(compact_tools_arr.len() <= 18);
        assert!(
            compact_raw.len() <= 14_336,
            "compact tools/list JSON-RPC response must be <= 14 KB, got {} bytes",
            compact_raw.len()
        );
        let compact_names: Vec<&str> = compact_tools_arr
            .iter()
            .map(|t| t["name"].as_str().unwrap())
            .collect();
        assert!(compact_names.contains(&"tool_search"));
        assert!(compact_names.contains(&"tool_call"));
        assert!(compact_names.contains(&"session_status"));
        assert!(compact_names.contains(&"batch_execute"));
        assert!(!compact_names.contains(&"navmesh_bake"));
        assert!(!compact_names.contains(&"terrain_create"));

        let shared_full = Arc::new(SharedState::new());
        let (tx_full, _rx_full) = mpsc::channel();
        let full_router = Router::with_tools_mode(shared_full, tx_full, McpToolsMode::Full);
        assert_eq!(full_router.tools_mode(), McpToolsMode::Full);
        let full_raw = full_router
            .handle_message(r#"{"jsonrpc":"2.0","id":2,"method":"tools/list"}"#)
            .unwrap();
        let full_val: Value = serde_json::from_str(&full_raw).unwrap();
        let full_tools_arr = full_val["result"]["tools"].as_array().unwrap();
        assert!(full_tools_arr.len() >= 148 + 11 + 2);
        assert!(
            full_raw.len() as f64 / compact_raw.len() as f64 >= 8.0,
            "expected >8x reduction: compact={} bytes, full={} bytes",
            compact_raw.len(),
            full_raw.len()
        );
    }

    #[test]
    fn tool_search_and_tool_call_and_domain_facades_dispatch_cleanly() {
        let (shared, router, rx) = test_router();
        shared.set_phase(SessionPhase::Compiling);

        // tool_search works immediately even while compiling.
        let dir_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"tool_search","arguments":{}}}"#,
            )
            .unwrap();
        let dir_val: Value = serde_json::from_str(&dir_raw).unwrap();
        assert_eq!(dir_val["result"]["isError"], false);
        let dir_payload: Value =
            serde_json::from_str(dir_val["result"]["content"][0]["text"].as_str().unwrap())
                .unwrap();
        assert_eq!(dir_payload["mode"], "directory");
        assert_eq!(dir_payload["totalUnderlyingTools"], 148);

        let search_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"tool_search","arguments":{"query":"navmesh"}}}"#,
            )
            .unwrap();
        let search_val: Value = serde_json::from_str(&search_raw).unwrap();
        assert_eq!(search_val["result"]["isError"], false);
        let search_payload: Value =
            serde_json::from_str(search_val["result"]["content"][0]["text"].as_str().unwrap())
                .unwrap();
        assert_eq!(search_payload["tools"][0]["name"], "navmesh");

        // tool_call to immediate tool works even while compiling.
        let status_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"tool_call","arguments":{"name":"session_status"}}}"#,
            )
            .unwrap();
        let status_val: Value = serde_json::from_str(&status_raw).unwrap();
        assert_eq!(status_val["result"]["isError"], false);
        let status_payload: Value =
            serde_json::from_str(status_val["result"]["content"][0]["text"].as_str().unwrap())
                .unwrap();
        assert_eq!(status_payload["phase"], "compiling");

        // Recursive tool_call must be rejected cleanly.
        let rec_raw = router
            .handle_message(
                r#"{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"tool_call","arguments":{"name":"tool_call","arguments":{"name":"session_status"}}}}"#,
            )
            .unwrap();
        let rec_val: Value = serde_json::from_str(&rec_raw).unwrap();
        assert_eq!(rec_val["result"]["isError"], true);
        let rec_payload: Value =
            serde_json::from_str(rec_val["result"]["content"][0]["text"].as_str().unwrap())
                .unwrap();
        assert_eq!(rec_payload["code"], "recursive_tool_call");

        // Unknown tool via tool_call returns structured tool error; unknown direct tool returns INVALID_PARAMS.
        let unk_via_meta: Value = serde_json::from_str(
            &router
                .handle_message(
                    r#"{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"tool_call","arguments":{"name":"nonexistent_xyz"}}}"#,
                )
                .unwrap(),
        )
        .unwrap();
        assert_eq!(unk_via_meta["result"]["isError"], true);
        let unk_payload: Value = serde_json::from_str(
            unk_via_meta["result"]["content"][0]["text"]
                .as_str()
                .unwrap(),
        )
        .unwrap();
        assert_eq!(unk_payload["code"], "unknown_tool");

        let unk_direct: Value = serde_json::from_str(
            &router
                .handle_message(
                    r#"{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"nonexistent_xyz"}}"#,
                )
                .unwrap(),
        )
        .unwrap();
        assert_eq!(unk_direct["error"]["code"], INVALID_PARAMS);

        // Switch to Edit phase and verify main-thread dispatch for:
        // 1) tool_call -> domain tool
        // 2) direct domain tool
        // 3) direct non-eager underlying tool
        // 4) batch_execute with mixed domain + underlying tools
        shared.set_phase(SessionPhase::Edit);

        let worker = thread::spawn(move || {
            let cmd1 = rx.recv().unwrap();
            assert_eq!(cmd1.tool, "navmesh_bake");
            assert_eq!(cmd1.arguments["agentRadius"], 0.6);
            cmd1.send_result(ToolOutput::Json(json!({ "baked": true })));

            let cmd2 = rx.recv().unwrap();
            assert_eq!(cmd2.tool, "tags_layers_get");
            cmd2.send_result(ToolOutput::Json(json!({ "tags": ["Untagged"] })));

            let cmd3 = rx.recv().unwrap();
            assert_eq!(cmd3.tool, "terrain_create");
            assert_eq!(cmd3.arguments["name"], "Hills");
            cmd3.send_result(ToolOutput::Json(json!({ "name": "Hills" })));

            let cmd4 = rx.recv().unwrap();
            assert_eq!(cmd4.tool, "batch_execute");
            let ops = cmd4.arguments["operations"].as_array().unwrap();
            assert_eq!(ops.len(), 2);
            assert_eq!(ops[0]["tool"], "material_create");
            assert_eq!(ops[0]["arguments"]["path"], "Assets/M.mat");
            assert_eq!(ops[1]["tool"], "prefab_create");
            assert_eq!(ops[1]["arguments"]["targetId"], "$0.id");
            cmd4.send_result(ToolOutput::Json(json!({ "succeeded": 2, "failed": 0 })));
        });

        let r1: Value = serde_json::from_str(
            &router
                .handle_message(
                    r#"{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"tool_call","arguments":{"name":"navmesh","arguments":{"action":"bake","params":{"agentRadius":0.6}}}}}"#,
                )
                .unwrap(),
        )
        .unwrap();
        assert_eq!(r1["result"]["isError"], false);

        let r2: Value = serde_json::from_str(
            &router
                .handle_message(
                    r#"{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"settings","arguments":{"domain":"tags_layers","action":"get"}}}"#,
                )
                .unwrap(),
        )
        .unwrap();
        assert_eq!(r2["result"]["isError"], false);

        let r3: Value = serde_json::from_str(
            &router
                .handle_message(
                    r#"{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"terrain_create","arguments":{"name":"Hills"}}}"#,
                )
                .unwrap(),
        )
        .unwrap();
        assert_eq!(r3["result"]["isError"], false);

        let r4: Value = serde_json::from_str(
            &router
                .handle_message(
                    r#"{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"batch_execute","arguments":{"operations":[{"tool":"material","arguments":{"action":"create","params":{"path":"Assets/M.mat"}}},{"tool":"prefab","arguments":{"action":"create","params":{"targetId":"$0.id"}}}]}}}"#,
                )
                .unwrap(),
        )
        .unwrap();
        assert_eq!(r4["result"]["isError"], false);

        worker.join().unwrap();
    }

    #[test]
    fn tool_call_and_batch_execute_validation_edge_cases_never_dispatch_to_main_thread() {
        let (shared, router, rx) = test_router();
        shared.set_phase(SessionPhase::Compiling);

        // tool_call -> tool_search works during busy phase, and null arguments default to {}.
        let via_tc: Value = serde_json::from_str(
            &router
                .handle_message(
                    r#"{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"tool_call","arguments":{"name":"tool_search","arguments":null}}}"#,
                )
                .unwrap(),
        )
        .unwrap();
        assert_eq!(via_tc["result"]["isError"], false);
        let via_tc_payload: Value =
            serde_json::from_str(via_tc["result"]["content"][0]["text"].as_str().unwrap()).unwrap();
        assert_eq!(via_tc_payload["mode"], "directory");

        // tool_call edge cases: unknown top-level param, non-object arguments.
        let extra_param: Value = serde_json::from_str(
            &router
                .handle_message(
                    r#"{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"tool_call","arguments":{"name":"session_status","extra":true}}}"#,
                )
                .unwrap(),
        )
        .unwrap();
        assert_eq!(extra_param["result"]["isError"], true);
        let extra_payload: Value = serde_json::from_str(
            extra_param["result"]["content"][0]["text"]
                .as_str()
                .unwrap(),
        )
        .unwrap();
        assert_eq!(extra_payload["code"], "invalid_argument");

        let non_obj_args: Value = serde_json::from_str(
            &router
                .handle_message(
                    r#"{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"tool_call","arguments":{"name":"session_status","arguments":[1,2,3]}}}"#,
                )
                .unwrap(),
        )
        .unwrap();
        assert_eq!(non_obj_args["result"]["isError"], true);
        let non_obj_payload: Value = serde_json::from_str(
            non_obj_args["result"]["content"][0]["text"]
                .as_str()
                .unwrap(),
        )
        .unwrap();
        assert_eq!(non_obj_payload["code"], "invalid_argument");

        shared.set_phase(SessionPhase::Edit);

        // tool_call("batch_execute", ...) rejects recursive batch_execute, tool_call, tool_search,
        // and valid op 0 + invalid domain op 1 up front WITHOUT sending anything to main thread.
        for (id, ops_json, expected_code, expected_index) in [
            (
                10,
                r#"[{"tool":"batch_execute","arguments":{"operations":[]}},{"tool":"tool_call","arguments":{"name":"shader_list"}}]"#,
                "recursive_batch",
                0,
            ),
            (
                11,
                r#"[{"tool":"tool_call","arguments":{"name":"shader_list"}}]"#,
                "disallowed_in_batch",
                0,
            ),
            (
                12,
                r#"[{"tool":"tool_search","arguments":{}}]"#,
                "disallowed_in_batch",
                0,
            ),
            (
                13,
                r#"[{"tool":"gameobject_create","arguments":{"name":"ShouldNotRun"}},{"tool":"prefab","arguments":{"action":"invalid_action"}}]"#,
                "invalid_argument",
                1,
            ),
        ] {
            let msg = format!(
                r#"{{"jsonrpc":"2.0","id":{id},"method":"tools/call","params":{{"name":"tool_call","arguments":{{"name":"batch_execute","arguments":{{"operations":{ops_json}}}}}}}}}"#
            );
            let resp: Value = serde_json::from_str(&router.handle_message(&msg).unwrap()).unwrap();
            assert_eq!(resp["result"]["isError"], true);
            let payload: Value =
                serde_json::from_str(resp["result"]["content"][0]["text"].as_str().unwrap())
                    .unwrap();
            assert_eq!(payload["code"], expected_code);
            assert_eq!(payload["details"]["index"], expected_index);
        }

        assert!(
            rx.try_recv().is_err(),
            "invalid batch_execute requests must never dispatch commands to the main thread"
        );
    }

    #[test]
    fn resolves_heavy_lifecycle_and_override_timeouts() {
        use crate::tools::{DEFAULT_COMMAND_TIMEOUT_MS, DEFAULT_LIFECYCLE_COMMAND_TIMEOUT_MS};

        // Heavy lifecycle tools default to 180s so large projects under load do not spuriously time out.
        for tool in [
            "play_enter",
            "play_stop",
            "tests_run",
            "scripts_compile",
            "scene_open",
            "scene_save",
            "scene_save_as",
            "scene_save_all",
            "asset_refresh",
            "asset_reimport",
            "navmesh_bake",
        ] {
            assert_eq!(
                resolve_tool_timeout_ms(tool, &json!({}), None),
                DEFAULT_LIFECYCLE_COMMAND_TIMEOUT_MS,
                "expected 180s default timeout for {tool}"
            );
        }

        // Ordinary tools keep the 30s default.
        assert_eq!(
            resolve_tool_timeout_ms("gameobject_create", &json!({}), None),
            DEFAULT_COMMAND_TIMEOUT_MS
        );

        // Explicit timeoutMs argument always overrides defaults and env override.
        assert_eq!(
            resolve_tool_timeout_ms("play_enter", &json!({ "timeoutMs": 45_000 }), Some(240_000)),
            45_000
        );

        // Zero timeoutMs falls back to resolved default rather than timing out immediately.
        assert_eq!(
            resolve_tool_timeout_ms("play_enter", &json!({ "timeoutMs": 0 }), None),
            DEFAULT_LIFECYCLE_COMMAND_TIMEOUT_MS
        );

        // Environment override raises/sets default for non-build-run tools.
        assert_eq!(
            resolve_tool_timeout_ms("play_enter", &json!({}), Some(240_000)),
            240_000
        );
        assert_eq!(
            resolve_tool_timeout_ms("gameobject_create", &json!({}), Some(90_000)),
            90_000
        );

        // build action=run still respects timeoutSeconds + 10s slack.
        assert_eq!(
            resolve_tool_timeout_ms(
                "build",
                &json!({ "action": "run", "timeoutSeconds": 120 }),
                Some(60_000)
            ),
            130_000
        );
    }
}

pub(crate) fn resolve_tool_timeout_ms(
    name: &str,
    arguments: &Value,
    env_override_ms: Option<u64>,
) -> u64 {
    if let Some(explicit) = arguments
        .get("timeoutMs")
        .and_then(Value::as_u64)
        .filter(|&ms| ms > 0)
    {
        return explicit;
    }
    if name == "build" {
        let action = arguments
            .get("action")
            .and_then(Value::as_str)
            .unwrap_or("list_targets");
        if action == "run" {
            let secs = arguments
                .get("timeoutSeconds")
                .and_then(Value::as_u64)
                .unwrap_or(crate::facade::DEFAULT_BUILD_TIMEOUT_SECONDS);
            return secs.saturating_mul(1000).saturating_add(10_000);
        }
    }
    env_override_ms.unwrap_or_else(|| default_timeout_ms_for_tool(name))
}
