pub mod facade;
pub mod http;
pub mod nunit;
pub mod protocol;
pub mod state;
pub mod stdio;
pub mod tools;

pub use facade::{
    EAGER_CORE_TOOL_NAMES, META_TOOL_CALL, META_TOOL_SEARCH, McpToolsMode, compact_tools,
    domain_tools, full_tools, is_domain_tool, is_meta_tool, is_registered_tool, meta_tools,
    resolve_domain_call, search_tools, tools_for_mode,
};
pub use http::HttpServer;
pub use nunit::{TestCaseResult, TestRunReport, parse_nunit_xml};
pub use protocol::{JsonRpcError, JsonRpcRequest, JsonRpcResponse, McpCommand, Router, ToolOutput};
pub use state::{
    CompileDiagnostic, CompileState, ConsoleBuffer, ConsoleCounts, ConsoleEntry, ConsoleLevel,
    ConsoleQueryResult, SessionPhase, SharedState, StageBreadcrumb, StatusSnapshot,
};
pub use stdio::StdioTransport;
pub use tools::{ToolDefinition, all_tools};

use anyhow::Result;
use std::{
    fs::File,
    net::SocketAddr,
    path::{Path, PathBuf},
    sync::{
        Arc,
        mpsc::{self, Receiver},
    },
    time::Duration,
};

#[derive(Clone, Debug, Default)]
pub struct McpConfig {
    pub enable_stdio: bool,
    pub http_addr: Option<SocketAddr>,
    /// Optional explicit Bearer token for `--mcp-http`. When `None`, a cryptographically
    /// random 256-bit per-session token is generated automatically.
    pub http_auth_token: Option<String>,
    /// Optional path to write the private (`0600` on Unix) HTTP session discovery JSON file.
    pub http_session_file: Option<PathBuf>,
    pub initial_snapshot: StatusSnapshot,
    /// When `None`, defaults to shutting down on stdio EOF if HTTP is not enabled.
    pub shutdown_on_stdio_eof: Option<bool>,
    /// Controls whether `tools/list` exposes the compact Progressive Discovery facade (default)
    /// or the full tool catalog.
    pub tools_mode: McpToolsMode,
}

impl McpConfig {
    pub fn stdio_only() -> Self {
        Self {
            enable_stdio: true,
            ..Self::default()
        }
    }

    pub fn http_only(addr: SocketAddr) -> Self {
        Self {
            http_addr: Some(addr),
            ..Self::default()
        }
    }
}

pub struct McpServer {
    shared: Arc<SharedState>,
    router: Arc<Router>,
    cmd_rx: Receiver<McpCommand>,
    http_addr: Option<SocketAddr>,
    http_url: Option<String>,
    http_auth_token: Option<String>,
    http_session_file: Option<PathBuf>,
    http_server: Option<HttpServer>,
    stdio_transport: Option<StdioTransport>,
}

impl McpServer {
    pub fn start(config: McpConfig) -> Result<Self> {
        Self::start_with_stdio_file(config, None)
    }

    /// Starts the MCP server using an already-redirected stdout [`File`] if the caller
    /// invoked [`StdioTransport::redirect_stdout_to_stderr`] earlier during process startup.
    pub fn start_with_stdio_file(config: McpConfig, stdio_out: Option<File>) -> Result<Self> {
        let shared = Arc::new(SharedState::with_snapshot(config.initial_snapshot));
        let (cmd_tx, cmd_rx) = mpsc::channel();
        let router = Arc::new(Router::with_tools_mode(
            Arc::clone(&shared),
            cmd_tx,
            config.tools_mode,
        ));

        let mut http_server = None;
        let mut http_addr = None;
        let mut http_url = None;
        let mut http_auth_token = None;
        let mut http_session_file = None;

        if let Some(bind_addr) = config.http_addr {
            let server = HttpServer::start_with_auth(
                bind_addr,
                Arc::clone(&shared),
                Arc::clone(&router),
                config.http_auth_token,
            )?;
            let url = server.http_url().to_string();
            let token = server.auth_token().to_string();
            http_addr = Some(server.addr());
            http_url = Some(url);
            http_auth_token = Some(token);
            http_server = Some(server);
        }

        let stdio_active = config.enable_stdio;
        shared.update_snapshot(|snap| {
            snap.http_url = http_url.clone();
            snap.stdio_active = stdio_active;
        });

        let stdio_transport = if config.enable_stdio {
            let out_file = match stdio_out {
                Some(f) => f,
                None => StdioTransport::redirect_stdout_to_stderr()?,
            };
            let shutdown_on_eof = config
                .shutdown_on_stdio_eof
                .unwrap_or(config.http_addr.is_none());
            let eof_shared = Arc::clone(&shared);
            let transport =
                StdioTransport::spawn_stdio(out_file, Arc::clone(&router), move || {
                    eof_shared.update_snapshot(|snap| {
                        snap.stdio_active = false;
                    });
                    if shutdown_on_eof {
                        eof_shared.request_shutdown();
                    }
                })?;
            Some(transport)
        } else {
            None
        };

        // Write the session discovery file only after both HTTP and stdio initialization succeed
        // so a failed startup never leaves an orphaned session file behind.
        if let (Some(path), Some(url), Some(token)) = (
            config.http_session_file,
            http_url.as_deref(),
            http_auth_token.as_deref(),
        ) {
            http::write_session_file(&path, url, token)?;
            http_session_file = Some(path);
        }

        Ok(Self {
            shared,
            router,
            cmd_rx,
            http_addr,
            http_url,
            http_auth_token,
            http_session_file,
            http_server,
            stdio_transport,
        })
    }

    pub fn try_recv(&self) -> Option<McpCommand> {
        self.cmd_rx.try_recv().ok()
    }

    pub fn recv_timeout(&self, timeout: Duration) -> Option<McpCommand> {
        self.cmd_rx.recv_timeout(timeout).ok()
    }

    pub fn shared(&self) -> &Arc<SharedState> {
        &self.shared
    }

    pub fn router(&self) -> &Arc<Router> {
        &self.router
    }

    pub fn http_addr(&self) -> Option<SocketAddr> {
        self.http_addr
    }

    pub fn http_url(&self) -> Option<String> {
        self.http_url.clone()
    }

    pub fn http_auth_token(&self) -> Option<&str> {
        self.http_auth_token.as_deref()
    }

    pub fn http_session_file(&self) -> Option<&Path> {
        self.http_session_file.as_deref()
    }

    pub fn shutdown(&mut self) {
        self.shared.request_shutdown();
        if let Some(stdio) = self.stdio_transport.take() {
            stdio.request_stop();
        }
        if let Some(mut http) = self.http_server.take() {
            http.shutdown();
        }
        if let (Some(path), Some(url), Some(token)) = (
            self.http_session_file.take(),
            self.http_url.as_deref(),
            self.http_auth_token.as_deref(),
        ) {
            http::remove_session_file_if_owned(&path, url, token);
        }
    }
}

impl Drop for McpServer {
    fn drop(&mut self) {
        self.shutdown();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::{Value, json};
    use std::{
        io::{Read, Write},
        net::{Ipv4Addr, TcpStream},
        thread,
    };

    #[test]
    fn mcp_server_end_to_end_http_command_queue() {
        let mut cfg = McpConfig::http_only(SocketAddr::from((Ipv4Addr::LOCALHOST, 0)));
        cfg.initial_snapshot.phase = SessionPhase::Edit;
        cfg.initial_snapshot.project_path = "/tmp/demo".to_string();

        let mut server = McpServer::start(cfg).unwrap();
        let addr = server.http_addr().unwrap();
        let token = server.http_auth_token().unwrap().to_string();
        assert_eq!(token.len(), 64);
        assert!(server.http_url().unwrap().ends_with("/mcp"));

        let client = thread::spawn(move || {
            let mut stream = TcpStream::connect(addr).unwrap();
            let body = r#"{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"gameobject_create","arguments":{"name":"Cube"}}}"#;
            let req = format!(
                "POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{}\r\nAuthorization: Bearer {token}\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: {}\r\n\r\n{}",
                addr.port(),
                body.len(),
                body
            );
            stream.write_all(req.as_bytes()).unwrap();
            let mut resp = String::new();
            stream.read_to_string(&mut resp).unwrap();
            resp
        });

        let cmd = server
            .recv_timeout(Duration::from_secs(15))
            .expect("expected main-thread McpCommand");
        assert_eq!(cmd.tool, "gameobject_create");
        assert_eq!(cmd.arguments["name"], "Cube");
        cmd.send_result(ToolOutput::json(
            json!({ "instanceId": 42, "name": "Cube" }),
        ));

        let raw_resp = client.join().unwrap();
        let (_, resp_body) = raw_resp.split_once("\r\n\r\n").unwrap();
        let parsed: Value = serde_json::from_str(resp_body).unwrap();
        assert_eq!(parsed["id"], 7);
        assert_eq!(parsed["result"]["isError"], false);
        let text = parsed["result"]["content"][0]["text"].as_str().unwrap();
        let inner: Value = serde_json::from_str(text).unwrap();
        assert_eq!(inner["instanceId"], 42);

        server.shutdown();
        assert!(server.shared().is_shutdown_requested());
    }
}
