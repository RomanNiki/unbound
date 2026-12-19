//! Interactive Edit Mode (`unbound edit`) main-thread session driver and MCP command executor.
//!
//! Runs identically inside a live `winit` window (via [`unbound_app::FrameDriver`]) or headless
//! with an offscreen GPU renderer (`--headless`), draining ordered MCP commands deterministically
//! on the engine's main loop while keeping the Rust-hosted MCP server alive across Play transitions,
//! script recompilation, and in-process domain reloads.

use anyhow::{Context, Result};
use serde_json::{Value, json};
use std::{
    path::PathBuf,
    process::Command,
    sync::{Arc, mpsc::SyncSender},
    time::{Duration, Instant},
};
use unbound_editor_ui::{
    CustomWindowMeta, EditorBridge, NativeGuiCommand, NativeGuiRequest, NativeGuiResponse,
    QueuedGuiCommand, RefreshFlags,
    app::{parse_assets, parse_prefab_overrides, parse_serialized_props},
    imgui_stream::{GuiCmd, GuiStreamSnapshot},
    state::{
        AssetEntry, AudioMixerStateData, BakedLightmapEntry, ComponentCatalogItem,
        ComponentPropMeta, ComponentSummary, GameObjectNode, LightExplorerData,
        LightExplorerEmissiveRow, LightExplorerLightProbeRow, LightExplorerLightRow,
        LightExplorerProbeRow, LightingStateData, LiveAudioMixerAsset, LiveAudioMixerGroup,
        LiveAudioMixerSnapshot, LiveAudioSourceRow, NavMeshAreaEntry, NavMeshStateData,
        OcclusionStateData, OcclusionVolumeRow, PhysicsDebugStatsData, PrefabOverridesData,
        RuntimeStatsData, SceneReferenceMatch, SceneTree, SerializedProp, SubAssetEntry,
        TransformData,
    },
};
use unbound_mcp::{
    CompileDiagnostic, CompileState, ConsoleLevel, McpCommand, McpServer, SessionPhase, ToolOutput,
    parse_nunit_xml,
};
use unbound_runtime::{
    FrameInput, Game,
    editor_gui_ffi::{
        BinOpWriter, GuiOpCode, NativeAssetPreviewInfo, NativeAudioPlaybackState,
        NativeAudioWaveform, NativeOpResponse, NativeShaderInfo, encode_ubi1,
    },
};

enum PendingOp {
    WaitFrames {
        remaining: u32,
        started_frame: u32,
        reply: SyncSender<ToolOutput>,
    },
    InputFrames {
        remaining: u32,
        summary: Value,
        reply: SyncSender<ToolOutput>,
    },
    PlayStep {
        remaining: u32,
        reply: SyncSender<ToolOutput>,
    },
    NativePlayStep {
        remaining: u32,
        label: String,
        refresh: RefreshFlags,
    },
    WaitFor {
        kind: String,
        args: Value,
        after_console_seq: u64,
        deadline: Instant,
        max_frames: u32,
        frames_waited: u32,
        reply: SyncSender<ToolOutput>,
    },
}

pub struct EditSession {
    game: Game,
    mcp: McpServer,
    project_root: PathBuf,
    unbound_dir: PathBuf,
    target: String,
    watch: bool,
    width: i32,
    height: i32,
    pending: Option<PendingOp>,
    should_quit: bool,
    last_play_state_flags: u8,
    last_edit_mouse_buttons: u32,
    last_edit_interaction_sync: Instant,
    gui_undo_group_open: bool,
    mcp_undo_group_open: bool,
    gui_bridge: Option<Arc<EditorBridge>>,
    prewarm_progress: Option<unbound_runtime::prewarm::PrewarmProgressHandle>,
    headless_renderer: Option<unbound_app::HeadlessRenderer>,
}

impl EditSession {
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        game: Game,
        mcp: McpServer,
        project_root: PathBuf,
        unbound_dir: PathBuf,
        target: String,
        watch: bool,
        width: i32,
        height: i32,
        headless_renderer: Option<unbound_app::HeadlessRenderer>,
        gui_bridge: Option<Arc<EditorBridge>>,
    ) -> Self {
        let mut session = Self {
            game,
            mcp,
            project_root,
            unbound_dir,
            target,
            watch,
            width,
            height,
            pending: None,
            should_quit: false,
            last_play_state_flags: 0,
            last_edit_mouse_buttons: 0,
            last_edit_interaction_sync: Instant::now() - Duration::from_secs(1),
            gui_undo_group_open: false,
            mcp_undo_group_open: false,
            gui_bridge,
            prewarm_progress: None,
            headless_renderer,
        };
        session.sync_status_from_managed();
        session.set_phase(SessionPhase::Edit);
        session
    }

    /// Attaches the live background upfront prewarm progress handle so Play Mode entry, active
    /// Play frames, and script compilation pause background prewarming cleanly between work items
    /// and resume automatically when returning to Edit Mode.
    pub fn with_prewarm_progress(
        mut self,
        progress: Option<unbound_runtime::prewarm::PrewarmProgressHandle>,
    ) -> Self {
        self.prewarm_progress = progress;
        self.sync_prewarm_for_phase(self.mcp.shared().phase());
        self
    }

    fn set_phase(&self, phase: SessionPhase) {
        self.mcp.shared().set_phase(phase);
        self.sync_prewarm_for_phase(phase);
    }

    fn sync_prewarm_for_phase(&self, phase: SessionPhase) {
        if let Some(prewarm) = &self.prewarm_progress {
            apply_prewarm_phase(prewarm, phase);
        }
    }

    /// Runs the interactive headless Edit-mode main loop until `session_close`, stdin EOF,
    /// a game quit request, or the optional `max_frames` limit is reached.
    /// When `screenshot` is provided, captures the final rendered offscreen GPU frame as a PNG
    /// before shutting down and flushing GPU caches.
    pub fn run_headless_loop(
        mut self,
        max_frames: Option<u32>,
        screenshot: Option<PathBuf>,
        mut overlay: Option<Box<dyn unbound_app::overlay::EditorOverlay>>,
    ) -> Result<()> {
        if screenshot.is_some() && self.headless_renderer.is_none() {
            self.finish_shutdown();
            anyhow::bail!(
                "headless edit --screenshot requires an initialized offscreen GPU renderer"
            );
        }

        let mut stepped_frames: u32 = 0;

        // Render one initial Edit frame so the GPU screen buffer and Edit camera are warm.
        if max_frames != Some(0) {
            if !self.game.step_headless_frame(self.width, self.height) {
                self.should_quit = true;
            } else {
                stepped_frames = 1;
                self.sync_status_from_managed();
                if let Some(bridge) = self.gui_bridge.as_ref() {
                    bridge.set_hierarchy_revision(unbound_runtime::hierarchy_revision());
                    bridge.set_has_custom_windows(unbound_runtime::has_custom_editor_windows());
                }
                if let (Some(renderer), Some(ov)) =
                    (self.headless_renderer.as_ref(), overlay.as_deref_mut())
                {
                    let _ = renderer.step_overlay_frame(
                        ov,
                        self.width.max(1) as u32,
                        self.height.max(1) as u32,
                    );
                }
            }
        }

        while !self.should_quit
            && !self.mcp.shared().is_shutdown_requested()
            && max_frames.is_none_or(|limit| stepped_frames < limit)
        {
            if self.pending.is_none() {
                let is_playing = matches!(
                    self.mcp.shared().phase(),
                    SessionPhase::Play | SessionPhase::Paused
                );
                if is_playing || max_frames.is_some() {
                    self.drain_commands();
                } else {
                    // In idle Edit mode, block briefly for immediate <1 ms MCP response with near-zero CPU.
                    if let Some(cmd) = self.mcp.recv_timeout(Duration::from_millis(16)) {
                        self.handle_command(cmd);
                        self.drain_commands();
                    }
                }
            }

            if self.should_quit || self.mcp.shared().is_shutdown_requested() {
                break;
            }

            self.poll_watch_and_compile();

            if !self.game.step_headless_frame(self.width, self.height) {
                self.should_quit = true;
                break;
            }
            stepped_frames = stepped_frames.saturating_add(1);

            self.advance_pending_after_frame();
            self.sync_play_state_from_atomic();
            if let Some(bridge) = self.gui_bridge.as_ref() {
                bridge.set_hierarchy_revision(unbound_runtime::hierarchy_revision());
                bridge.set_has_custom_windows(unbound_runtime::has_custom_editor_windows());
            }
            if let (Some(renderer), Some(ov)) =
                (self.headless_renderer.as_ref(), overlay.as_deref_mut())
            {
                let _ = renderer.step_overlay_frame(
                    ov,
                    self.width.max(1) as u32,
                    self.height.max(1) as u32,
                );
            }
        }

        if overlay.is_some() {
            // Drain any final native GUI reads requested by the last UI frame before capture.
            self.drain_commands();
        }

        let capture_result = if let Some(path) = screenshot.as_deref() {
            match (self.headless_renderer.as_ref(), overlay.as_deref_mut()) {
                (Some(renderer), Some(ov)) => renderer.capture_overlay_png(
                    ov,
                    self.width.max(1) as u32,
                    self.height.max(1) as u32,
                    path,
                ),
                (Some(renderer), None) => {
                    renderer.capture_png(self.width.max(1) as u32, self.height.max(1) as u32, path)
                }
                (None, _) => Err(anyhow::anyhow!(
                    "headless edit --screenshot requires an initialized offscreen GPU renderer"
                )),
            }
        } else {
            Ok(())
        };

        if let Some(mut ov) = overlay {
            ov.shutdown();
        }
        self.finish_shutdown();
        capture_result
    }

    fn finish_shutdown(&mut self) {
        self.set_phase(SessionPhase::ShuttingDown);
        if let Some(op) = self.pending.take() {
            let reply = match op {
                PendingOp::WaitFrames { reply, .. }
                | PendingOp::InputFrames { reply, .. }
                | PendingOp::PlayStep { reply, .. }
                | PendingOp::WaitFor { reply, .. } => Some(reply),
                PendingOp::NativePlayStep { .. } => None,
            };
            if let Some(reply) = reply {
                let _ = reply.send(ToolOutput::Error {
                    code: "shutting_down".into(),
                    message: "Edit session shut down before the operation completed.".into(),
                    stack_trace: None,
                    phase: SessionPhase::ShuttingDown.as_str().into(),
                    details: None,
                });
            }
        }
        unbound_runtime::set_log_sink(None);
        self.game.shutdown();
        if let Some(renderer) = self.headless_renderer.as_mut() {
            renderer.flush_caches();
        }
        self.mcp.shutdown();
    }

    fn drain_commands(&mut self) {
        while self.pending.is_none() && !self.should_quit {
            if let Some(cmd) = self.mcp.try_recv() {
                if self.gui_undo_group_open {
                    self.close_gui_undo_group();
                }
                if let Some(bridge) = self.gui_bridge.as_ref() {
                    bridge.invalidate_editors(&cmd.tool);
                }
                self.track_mcp_undo_group(&cmd.tool);
                self.handle_command(cmd);
                continue;
            }
            let Some(gui_cmd) = self
                .gui_bridge
                .as_ref()
                .and_then(|b| b.pop_native_command())
            else {
                break;
            };
            if self.mcp_undo_group_open {
                self.close_mcp_undo_group();
            }
            self.exec_native_gui_command(gui_cmd);
        }
        self.drain_native_gui_reads();
    }

    fn track_mcp_undo_group(&mut self, tool: &str) {
        match tool {
            "undo_begin_group" => self.mcp_undo_group_open = true,
            "undo_end_group" | "play_enter" | "play_stop" | "scene_new" | "scene_open" => {
                self.mcp_undo_group_open = false;
            }
            _ => {}
        }
    }

    fn close_gui_undo_group(&mut self) {
        self.gui_undo_group_open = false;
        if let Ok(ffi) = self.game.editor_gui_ffi() {
            let mut w = BinOpWriter::new();
            w.write_bool(true);
            let _ = ffi.execute_op(GuiOpCode::UndoEndGroup, &w.finish());
        }
    }

    fn close_mcp_undo_group(&mut self) {
        self.mcp_undo_group_open = false;
        let _ = self.exec_managed_raw("undo_end_group", json!({ "collapse": true }));
    }

    /// Executes one strongly typed Editor GUI authoring command directly over CoreCLR binary FFI
    /// (`EditorGuiNativeBridge.ExecuteGuiOp`) — zero JSON serialization and zero `McpCommand`
    /// dispatch, sharing the single Undo/Redo stack and dirty tracking with external MCP.
    fn exec_native_gui_command(&mut self, queued: QueuedGuiCommand) {
        let QueuedGuiCommand {
            command,
            label,
            refresh,
            selection_seq,
            ..
        } = queued;

        // Special commands handled on the Rust session layer (compile/reload & multi-frame play step).
        match command {
            NativeGuiCommand::ScriptsCompile { reload, force } => {
                let error = match self.run_compile_and_reload(reload, force) {
                    ToolOutput::Error { message, .. } => Some(message),
                    _ => None,
                };
                if let Some(bridge) = self.gui_bridge.as_ref() {
                    bridge.push_native_response(NativeGuiResponse::CommandApplied {
                        label,
                        refresh,
                        error,
                    });
                }
                return;
            }
            NativeGuiCommand::PlayStep { frames } => {
                let frames = frames.clamp(1, 1000);
                let result = self
                    .game
                    .editor_gui_ffi()
                    .and_then(|ffi| ffi.execute_op(GuiOpCode::PlayStep, &[]));
                match result {
                    Ok(NativeOpResponse::Ok(_)) => {
                        self.pending = Some(PendingOp::NativePlayStep {
                            remaining: frames,
                            label,
                            refresh,
                        });
                    }
                    Ok(NativeOpResponse::Err { message, .. }) => {
                        if let Some(bridge) = self.gui_bridge.as_ref() {
                            bridge.push_native_response(NativeGuiResponse::CommandApplied {
                                label,
                                refresh,
                                error: Some(message),
                            });
                        }
                    }
                    Err(err) => {
                        if let Some(bridge) = self.gui_bridge.as_ref() {
                            bridge.push_native_response(NativeGuiResponse::CommandApplied {
                                label,
                                refresh,
                                error: Some(format!("{err:#}")),
                            });
                        }
                    }
                }
                return;
            }
            _ => {}
        }

        match &command {
            NativeGuiCommand::UndoBeginGroup { .. } => self.gui_undo_group_open = true,
            NativeGuiCommand::UndoEndGroup { .. }
            | NativeGuiCommand::PlayEnter { .. }
            | NativeGuiCommand::PlayStop
            | NativeGuiCommand::SceneNew { .. }
            | NativeGuiCommand::SceneOpen { .. } => self.gui_undo_group_open = false,
            _ => {}
        }

        if matches!(command, NativeGuiCommand::PlayEnter { .. }) {
            self.set_phase(SessionPhase::EnteringPlay);
        } else if matches!(command, NativeGuiCommand::PlayStop) {
            self.set_phase(SessionPhase::ExitingPlay);
        }

        if matches!(
            command,
            NativeGuiCommand::Undo { .. } | NativeGuiCommand::Redo { .. }
        ) && let Some(bridge) = self.gui_bridge.as_ref()
        {
            bridge.invalidate_editors(command.kind_key());
        }

        let is_inspector_only = matches!(
            command,
            NativeGuiCommand::TransformSet { .. }
                | NativeGuiCommand::MultiTransformSet { .. }
                | NativeGuiCommand::PropertySet { .. }
                | NativeGuiCommand::MultiPropertySet { .. }
                | NativeGuiCommand::AssetPropertySet { .. }
                | NativeGuiCommand::MaterialSetShader { .. }
                | NativeGuiCommand::ComponentReset { .. }
                | NativeGuiCommand::ObjectIconSet { .. }
                | NativeGuiCommand::ColliderEditSet { .. }
        );
        let is_structural = matches!(
            command,
            NativeGuiCommand::PlayEnter { .. }
                | NativeGuiCommand::PlayStop
                | NativeGuiCommand::PlayPause
                | NativeGuiCommand::PlayResume
                | NativeGuiCommand::SceneNew { .. }
                | NativeGuiCommand::SceneOpen { .. }
                | NativeGuiCommand::SceneClose { .. }
                | NativeGuiCommand::SceneSetActive { .. }
                | NativeGuiCommand::SceneSave { .. }
                | NativeGuiCommand::SceneSaveAll
                | NativeGuiCommand::EditorSelectionSet { .. }
                | NativeGuiCommand::Undo { .. }
                | NativeGuiCommand::Redo { .. }
                | NativeGuiCommand::GameObjectCreate { .. }
                | NativeGuiCommand::GameObjectDuplicate { .. }
                | NativeGuiCommand::GameObjectDelete { .. }
                | NativeGuiCommand::GameObjectModify { .. }
                | NativeGuiCommand::MultiGameObjectModify { .. }
                | NativeGuiCommand::ComponentAdd { .. }
                | NativeGuiCommand::MultiComponentAdd { .. }
                | NativeGuiCommand::ComponentPasteAsNew { .. }
                | NativeGuiCommand::ComponentRemove { .. }
                | NativeGuiCommand::ComponentSetEnabled { .. }
                | NativeGuiCommand::ComponentReorder { .. }
                | NativeGuiCommand::UiCreate { .. }
                | NativeGuiCommand::PrefabInstantiate { .. }
                | NativeGuiCommand::PrefabCreate { .. }
                | NativeGuiCommand::PrefabUnpack { .. }
                | NativeGuiCommand::PrefabOverrideApply { .. }
                | NativeGuiCommand::PrefabOverrideRevert { .. }
                | NativeGuiCommand::PrefabEditOpen { .. }
                | NativeGuiCommand::PrefabEditSave
                | NativeGuiCommand::PrefabEditClose { .. }
                | NativeGuiCommand::StageNavigateTo { .. }
                | NativeGuiCommand::PrefabStageSetOptions { .. }
                | NativeGuiCommand::TagsLayersSet { .. }
                | NativeGuiCommand::RenderSettingsSet { .. }
                | NativeGuiCommand::PhysicsSettingsSet { .. }
                | NativeGuiCommand::BuildSettingsSet { .. }
                | NativeGuiCommand::QualitySettingsSet { .. }
                | NativeGuiCommand::PlayerSettingsSet { .. }
                | NativeGuiCommand::ProjectSettingsSet { .. }
                | NativeGuiCommand::SetAsyncShaderCompilation { .. }
                | NativeGuiCommand::MenuExecute { .. }
                | NativeGuiCommand::CustomWindowClose { .. }
                | NativeGuiCommand::NavMeshBake { .. }
                | NativeGuiCommand::NavMeshClear
                | NativeGuiCommand::NavMeshSetArea { .. }
                | NativeGuiCommand::LightingSettingsSet { .. }
                | NativeGuiCommand::LightingBake
                | NativeGuiCommand::LightingClear
                | NativeGuiCommand::OcclusionBake { .. }
                | NativeGuiCommand::OcclusionClear
                | NativeGuiCommand::AudioMixerMasterSet { .. }
                | NativeGuiCommand::AudioMixerGroupSet { .. }
                | NativeGuiCommand::AudioMixerSnapshotSet { .. }
                | NativeGuiCommand::OpenSpriteEditor { .. }
        );
        let is_asset_mut = refresh.assets
            || matches!(
                command,
                NativeGuiCommand::AssetCreate { .. }
                    | NativeGuiCommand::AssetCopy { .. }
                    | NativeGuiCommand::AssetMove { .. }
                    | NativeGuiCommand::AssetDelete { .. }
                    | NativeGuiCommand::AssetRefresh
                    | NativeGuiCommand::AssetReimport { .. }
                    | NativeGuiCommand::ImporterApply { .. }
                    | NativeGuiCommand::MaterialSetShader { .. }
                    | NativeGuiCommand::PrefabCreate { .. }
                    | NativeGuiCommand::PrefabEditSave
            );
        let is_status_sync_only = matches!(
            command,
            NativeGuiCommand::EditorCameraSet { .. }
                | NativeGuiCommand::EditorCameraFocus { .. }
                | NativeGuiCommand::EditorToolSet { .. }
                | NativeGuiCommand::SceneDragPreview { .. }
                | NativeGuiCommand::UndoBeginGroup { .. }
                | NativeGuiCommand::UndoEndGroup { .. }
        );

        if let NativeGuiCommand::ImporterApply { data, action } = &command {
            let path = data.asset_path.clone();
            let apply_res = self
                .game
                .editor_gui_ffi()
                .and_then(|ffi| ffi.apply_importer(data, *action));
            self.sync_status_from_managed();
            if let Some(bridge) = self.gui_bridge.as_ref() {
                bridge.bump_inspector_revision();
                bridge.bump_asset_revision();
                let resp = match apply_res {
                    Ok(refreshed) => NativeGuiResponse::ImporterData {
                        path,
                        result: Ok(refreshed),
                    },
                    Err(err) => NativeGuiResponse::ImporterData {
                        path,
                        result: Err(format!("{err:#}")),
                    },
                };
                bridge.push_native_response(resp);
            }
            return;
        }

        let (op, payload) = encode_native_gui_command(&command);
        let exec_result = self
            .game
            .editor_gui_ffi()
            .and_then(|ffi| ffi.execute_op(op, &payload));

        if is_structural || is_inspector_only || is_status_sync_only {
            self.sync_status_from_managed();
        }
        if let Some(bridge) = self.gui_bridge.as_ref() {
            if let Some(seq) = selection_seq {
                bridge.ack_selection_seq(seq);
            }
            if is_structural {
                bridge.bump_mutation_revision();
            } else if is_inspector_only {
                bridge.bump_inspector_revision();
            }
            if is_asset_mut {
                bridge.bump_asset_revision();
            }

            let resp = match exec_result {
                Ok(NativeOpResponse::Ok(data)) => match command {
                    NativeGuiCommand::TagsLayersSet { .. } => {
                        NativeGuiResponse::TagsLayers { data }
                    }
                    NativeGuiCommand::RenderSettingsSet { .. } => {
                        NativeGuiResponse::RenderSettings { data }
                    }
                    NativeGuiCommand::PhysicsSettingsSet { .. } => {
                        NativeGuiResponse::PhysicsSettings { data }
                    }
                    NativeGuiCommand::BuildSettingsSet { .. } => {
                        NativeGuiResponse::BuildSettings { data }
                    }
                    NativeGuiCommand::QualitySettingsSet { .. } => {
                        NativeGuiResponse::QualitySettings { data }
                    }
                    NativeGuiCommand::PlayerSettingsSet { .. } => {
                        NativeGuiResponse::PlayerSettings { data }
                    }
                    NativeGuiCommand::ProjectSettingsSet { key, .. } => {
                        NativeGuiResponse::ProjectSettingsWritten { key, data }
                    }
                    NativeGuiCommand::AnimationClipSetCurve { path, .. } => {
                        NativeGuiResponse::AnimationClip { path, data }
                    }
                    NativeGuiCommand::AnimatorControllerEdit { path, .. } => {
                        NativeGuiResponse::AnimatorController { path, data }
                    }
                    NativeGuiCommand::NavMeshBake { .. }
                    | NativeGuiCommand::NavMeshClear
                    | NativeGuiCommand::NavMeshSetArea { .. } => NativeGuiResponse::NavMeshState {
                        data: parse_navmesh_state(&data),
                    },
                    NativeGuiCommand::LightingSettingsSet { .. }
                    | NativeGuiCommand::LightingBake
                    | NativeGuiCommand::LightingClear => NativeGuiResponse::LightingState {
                        data: parse_lighting_state(&data),
                    },
                    NativeGuiCommand::AudioMixerMasterSet { .. }
                    | NativeGuiCommand::AudioMixerGroupSet { .. }
                    | NativeGuiCommand::AudioMixerSnapshotSet { .. } => {
                        NativeGuiResponse::AudioMixerState {
                            data: parse_audio_mixer_state(&data),
                        }
                    }
                    NativeGuiCommand::OcclusionBake { .. } | NativeGuiCommand::OcclusionClear => {
                        NativeGuiResponse::OcclusionState {
                            data: parse_occlusion_state(&data),
                        }
                    }
                    _ => NativeGuiResponse::CommandApplied {
                        label,
                        refresh,
                        error: None,
                    },
                },
                Ok(NativeOpResponse::Err { message, .. }) => NativeGuiResponse::CommandApplied {
                    label,
                    refresh,
                    error: Some(message),
                },
                Err(err) => NativeGuiResponse::CommandApplied {
                    label,
                    refresh,
                    error: Some(format!("{err:#}")),
                },
            };
            bridge.push_native_response(resp);
        }
    }

    /// Serves all queued Editor GUI panel reads directly over CoreCLR binary/native FFI
    /// (`Unbound.Host.EditorGuiNativeBridge`) with zero JSON serialization and zero `McpCommand`
    /// dispatch. Always emits a response per request so GUI in-flight guards never stall.
    fn drain_native_gui_reads(&mut self) {
        let Some(bridge) = self.gui_bridge.clone() else {
            return;
        };
        while let Some(req) = bridge.pop_native_read() {
            let resp = self.exec_native_gui_read(req);
            bridge.push_native_response(resp);
        }
    }

    fn exec_native_gui_read(&self, req: NativeGuiRequest) -> NativeGuiResponse {
        let ffi = match self.game.editor_gui_ffi() {
            Ok(ffi) => ffi,
            Err(err) => {
                tracing::warn!("EditorGuiNativeBridge unavailable: {err:#}");
                return empty_native_gui_response(req);
            }
        };
        match req {
            NativeGuiRequest::Hierarchy => {
                let start = Instant::now();
                let scenes = match ffi.read_hierarchy() {
                    Ok(raw) => raw.into_iter().map(convert_native_scene).collect(),
                    Err(err) => {
                        tracing::warn!("native hierarchy read failed: {err:#}");
                        Vec::new()
                    }
                };
                NativeGuiResponse::Hierarchy {
                    scenes,
                    elapsed: start.elapsed(),
                }
            }
            NativeGuiRequest::AssetList { limit } => {
                let assets = match ffi.read_asset_list(limit.min(i32::MAX as usize) as i32) {
                    Ok(raw) => raw
                        .into_iter()
                        .map(|a| AssetEntry {
                            path: a.path,
                            name: a.name,
                            guid: a.guid,
                            asset_type: a.asset_type,
                            short_type: a.short_type,
                            is_folder: a.is_folder,
                            has_sub_assets: a.has_sub_assets,
                            parent_folder: a.parent_folder,
                            labels: a.labels,
                        })
                        .collect(),
                    Err(err) => {
                        tracing::warn!("native asset list read failed: {err:#}");
                        Vec::new()
                    }
                };
                NativeGuiResponse::AssetList { assets }
            }
            NativeGuiRequest::InspectorTransform {
                go_id,
                instance_id,
                extra_instance_ids,
            } => {
                let mut ids = Vec::with_capacity(1 + extra_instance_ids.len());
                ids.push(instance_id);
                ids.extend_from_slice(&extra_instance_ids);
                let transform = match ffi.read_multi_transform(&ids) {
                    Ok(Some(snap)) => {
                        let single = ffi.read_transform(instance_id).ok().flatten();
                        Some(TransformData {
                            go_id: go_id.clone(),
                            local_position: snap.local_position,
                            local_euler_angles: snap.local_euler_angles,
                            local_scale: snap.local_scale,
                            world_position: single
                                .map(|s| s.world_position)
                                .unwrap_or(snap.local_position),
                            world_euler_angles: single
                                .map(|s| s.world_euler_angles)
                                .unwrap_or(snap.local_euler_angles),
                            pos_mixed: snap.pos_mixed,
                            rot_mixed: snap.rot_mixed,
                            scale_mixed: snap.scale_mixed,
                            static_flags_and: snap.static_flags_and,
                            static_flags_or: snap.static_flags_or,
                            primary_local_file_id: snap.primary_local_file_id,
                            primary_instance_id: snap.primary_instance_id,
                            icon_preset_id: snap.icon_preset_id,
                        })
                    }
                    Ok(None) => None,
                    Err(err) => {
                        tracing::warn!("native multi-transform read failed: {err:#}");
                        None
                    }
                };
                NativeGuiResponse::InspectorTransform { go_id, transform }
            }
            NativeGuiRequest::InspectorProps {
                go_id,
                comp_id,
                instance_id,
                extra_instance_ids,
                debug_mode,
            } => {
                let mut ids = Vec::with_capacity(1 + extra_instance_ids.len());
                ids.push(instance_id);
                ids.extend_from_slice(&extra_instance_ids);
                let (props, meta) = match ffi.read_component_properties_multi(&ids, debug_mode) {
                    Ok(block) => {
                        let meta = ComponentPropMeta {
                            target_count: block.target_count,
                            primary_instance_id: block.primary_instance_id,
                            primary_local_file_id: block.primary_local_file_id,
                            is_debug_mode: block.is_debug_mode,
                        };
                        let props = block
                            .props
                            .into_iter()
                            .map(|p| SerializedProp {
                                property_path: p.property_path,
                                name: p.name,
                                property_type: p.property_type,
                                type_name: p.type_name,
                                is_array: p.is_array,
                                has_multiple_different_values: p.has_multiple_different_values,
                                is_hidden_in_inspector: p.is_hidden_in_inspector,
                                is_flags_enum: p.is_flags_enum,
                                is_serialize_reference: p.is_serialize_reference,
                                is_read_only: p.is_read_only,
                                is_delayed: p.is_delayed,
                                headers: p.headers,
                                space_height: p.space_height,
                                tooltip: p.tooltip,
                                range: p.range,
                                min_value: p.min_value,
                                text_area: p.text_area,
                                color_usage: p.color_usage,
                                formerly_serialized_as: p.formerly_serialized_as,
                                managed_ref_base_type: p.managed_ref_base_type,
                                managed_ref_current_type: p.managed_ref_current_type,
                                inspector_name: p.inspector_name,
                                value: p.value,
                            })
                            .collect();
                        (props, meta)
                    }
                    Err(err) => {
                        tracing::warn!("native property read failed: {err:#}");
                        (Vec::new(), ComponentPropMeta::default())
                    }
                };
                NativeGuiResponse::InspectorProps {
                    go_id,
                    comp_id,
                    props,
                    meta,
                }
            }
            NativeGuiRequest::ComponentCatalog => {
                let data = exec_op_value(&ffi, GuiOpCode::ComponentCatalogGet, &[]);
                let generation = data.get("generation").and_then(|v| v.as_u64()).unwrap_or(0);
                let items = data
                    .get("items")
                    .and_then(|v| v.as_array())
                    .map(|arr| {
                        arr.iter()
                            .filter_map(|it| {
                                let type_name = it.get("typeName")?.as_str()?.to_string();
                                Some(ComponentCatalogItem {
                                    menu_path: it
                                        .get("menuPath")
                                        .and_then(|v| v.as_str())
                                        .unwrap_or(&type_name)
                                        .to_string(),
                                    category: it
                                        .get("category")
                                        .and_then(|v| v.as_str())
                                        .unwrap_or("Miscellaneous")
                                        .to_string(),
                                    display_name: it
                                        .get("displayName")
                                        .and_then(|v| v.as_str())
                                        .unwrap_or(&type_name)
                                        .to_string(),
                                    full_name: it
                                        .get("fullName")
                                        .and_then(|v| v.as_str())
                                        .unwrap_or(&type_name)
                                        .to_string(),
                                    type_name,
                                    is_script: it
                                        .get("isScript")
                                        .and_then(|v| v.as_bool())
                                        .unwrap_or(false),
                                    order: it.get("order").and_then(|v| v.as_i64()).unwrap_or(0)
                                        as i32,
                                })
                            })
                            .collect()
                    })
                    .unwrap_or_default();
                NativeGuiResponse::ComponentCatalog { generation, items }
            }
            NativeGuiRequest::FindReferencesInScene { target_id, label } => {
                let mut w = BinOpWriter::new();
                w.write_str(&target_id);
                let data = exec_op_value(&ffi, GuiOpCode::FindReferencesInScene, &w.finish());
                let matches = data
                    .get("matches")
                    .and_then(|v| v.as_array())
                    .map(|arr| {
                        arr.iter()
                            .filter_map(|m| {
                                Some(SceneReferenceMatch {
                                    id: m.get("id")?.as_str()?.to_string(),
                                    name: m
                                        .get("name")
                                        .and_then(|v| v.as_str())
                                        .unwrap_or("")
                                        .to_string(),
                                    path: m
                                        .get("path")
                                        .and_then(|v| v.as_str())
                                        .unwrap_or("")
                                        .to_string(),
                                    component_name: m
                                        .get("componentName")
                                        .and_then(|v| v.as_str())
                                        .unwrap_or("")
                                        .to_string(),
                                    property_path: m
                                        .get("propertyPath")
                                        .and_then(|v| v.as_str())
                                        .unwrap_or("")
                                        .to_string(),
                                })
                            })
                            .collect()
                    })
                    .unwrap_or_default();
                NativeGuiResponse::FindReferencesInScene { label, matches }
            }
            NativeGuiRequest::MaterialProperties { path } => {
                let mut w = BinOpWriter::new();
                w.write_str(&path);
                let data = exec_op_value(&ffi, GuiOpCode::AssetPropertyGet, &w.finish());
                NativeGuiResponse::MaterialProperties {
                    path,
                    props: parse_serialized_props(&data),
                }
            }
            NativeGuiRequest::InspectorCustomGui {
                go_id,
                comp_id,
                instance_id,
                extra_instance_ids,
                view_width,
            } => {
                let mut ids = Vec::with_capacity(1 + extra_instance_ids.len());
                ids.push(instance_id);
                ids.extend(extra_instance_ids);
                let stream = match ffi.read_inspector_custom_gui(&ids, view_width) {
                    Ok(raw) => convert_native_gui_stream(raw),
                    Err(err) => {
                        tracing::warn!("native custom inspector read failed: {err:#}");
                        GuiStreamSnapshot::default()
                    }
                };
                NativeGuiResponse::InspectorCustomGui {
                    go_id,
                    comp_id,
                    stream,
                }
            }
            NativeGuiRequest::InspectorCustomGuiEvents {
                go_id,
                comp_id,
                instance_id,
                extra_instance_ids,
                view_width,
                events,
            } => {
                let mut ids = Vec::with_capacity(1 + extra_instance_ids.len());
                ids.push(instance_id);
                ids.extend(extra_instance_ids);
                let native_events = convert_gui_events_to_native(events);
                let stream = match ffi.dispatch_inspector_custom_gui_events(
                    &ids,
                    view_width,
                    &native_events,
                ) {
                    Ok(raw) => convert_native_gui_stream(raw),
                    Err(err) => {
                        tracing::warn!("native custom inspector event dispatch failed: {err:#}");
                        GuiStreamSnapshot::default()
                    }
                };
                NativeGuiResponse::InspectorCustomGui {
                    go_id,
                    comp_id,
                    stream,
                }
            }
            NativeGuiRequest::CustomWindowsList => {
                let windows = match ffi.read_custom_windows() {
                    Ok(raw) => raw
                        .into_iter()
                        .map(|w| CustomWindowMeta {
                            window_id: w.window_id,
                            instance_id: w.instance_id,
                            type_name: w.type_name,
                            title: w.title,
                        })
                        .collect(),
                    Err(err) => {
                        tracing::warn!("native custom windows read failed: {err:#}");
                        Vec::new()
                    }
                };
                NativeGuiResponse::CustomWindowsList { windows }
            }
            NativeGuiRequest::CustomWindowRender {
                window_id,
                instance_id,
                width,
                height,
            } => {
                let stream = match ffi.read_custom_window_render(instance_id, width, height) {
                    Ok(raw) => convert_native_gui_stream(raw),
                    Err(err) => {
                        tracing::warn!("native custom window render failed: {err:#}");
                        GuiStreamSnapshot::default()
                    }
                };
                NativeGuiResponse::CustomWindowRender { window_id, stream }
            }
            NativeGuiRequest::CustomWindowEvents {
                window_id,
                instance_id,
                width,
                height,
                events,
            } => {
                let native_events = convert_gui_events_to_native(events);
                let stream = match ffi.dispatch_custom_window_events(
                    instance_id,
                    width,
                    height,
                    &native_events,
                ) {
                    Ok(raw) => convert_native_gui_stream(raw),
                    Err(err) => {
                        tracing::warn!("native custom window event dispatch failed: {err:#}");
                        GuiStreamSnapshot::default()
                    }
                };
                NativeGuiResponse::CustomWindowRender { window_id, stream }
            }
            NativeGuiRequest::RuntimeStats => {
                let stats = match ffi.read_runtime_stats() {
                    Ok(s) => RuntimeStatsData {
                        draw_calls: s.draw_calls,
                        batches: s.batches,
                        set_pass_calls: s.set_pass_calls,
                        triangles: s.triangles,
                        vertices: s.vertices,
                        managed_heap_mb: s.managed_heap_mb,
                        fps: s.fps,
                        frame_time_ms: s.frame_time_ms,
                        delta_time_ms: s.delta_time_ms,
                        frame_count: s.frame_count,
                        gc_gen0: s.gc_gen0,
                        gc_gen1: s.gc_gen1,
                        gc_gen2: s.gc_gen2,
                        game_object_count: s.game_object_count,
                        active_camera_count: s.active_camera_count,
                        active_audio_source_count: s.active_audio_source_count,
                        playing_audio_source_count: s.playing_audio_source_count,
                        rigidbody_count: s.rigidbody_count,
                        rigidbody2d_count: s.rigidbody2d_count,
                        screen_width: s.screen_width,
                        screen_height: s.screen_height,
                        cpu_scripts_ms: s.cpu_scripts_ms,
                        cpu_physics_ms: s.cpu_physics_ms,
                        cpu_rendering_ms: s.cpu_rendering_ms,
                        cpu_animation_ms: s.cpu_animation_ms,
                        cpu_audio_ms: s.cpu_audio_ms,
                        cpu_ui_ms: s.cpu_ui_ms,
                        cpu_wait_ms: s.cpu_wait_ms,
                        gc_alloc_bytes_frame: s.gc_alloc_bytes_frame,
                        native_memory_mb: s.native_memory_mb,
                        gc_reserved_mb: s.gc_reserved_mb,
                    },
                    Err(err) => {
                        tracing::warn!("native runtime stats read failed: {err:#}");
                        RuntimeStatsData::default()
                    }
                };
                NativeGuiResponse::RuntimeStats { stats }
            }
            NativeGuiRequest::TagsLayers => {
                let data = exec_op_value(&ffi, GuiOpCode::TagsLayersGet, &[]);
                NativeGuiResponse::TagsLayers { data }
            }
            NativeGuiRequest::RenderSettings => {
                let data = exec_op_value(&ffi, GuiOpCode::RenderSettingsGet, &[]);
                NativeGuiResponse::RenderSettings { data }
            }
            NativeGuiRequest::PhysicsSettings => {
                let data = exec_op_value(&ffi, GuiOpCode::PhysicsSettingsGet, &[]);
                NativeGuiResponse::PhysicsSettings { data }
            }
            NativeGuiRequest::BuildSettings => {
                let data = exec_op_value(&ffi, GuiOpCode::BuildSettingsGet, &[]);
                NativeGuiResponse::BuildSettings { data }
            }
            NativeGuiRequest::QualitySettings => {
                let data = exec_op_value(&ffi, GuiOpCode::QualitySettingsGet, &[]);
                NativeGuiResponse::QualitySettings { data }
            }
            NativeGuiRequest::PlayerSettings => {
                let data = exec_op_value(&ffi, GuiOpCode::PlayerSettingsGet, &[]);
                NativeGuiResponse::PlayerSettings { data }
            }
            NativeGuiRequest::ProjectSettings {
                key,
                section,
                asset_name,
            } => {
                let payload = encode_project_settings_get(&section, asset_name.as_deref());
                let result = match ffi.execute_op(GuiOpCode::ProjectSettingsGet, &payload) {
                    Ok(NativeOpResponse::Ok(v)) => Ok(v),
                    Ok(NativeOpResponse::Err { message, .. }) => Err(message),
                    Err(err) => Err(format!("{err:#}")),
                };
                NativeGuiResponse::ProjectSettingsPage { key, result }
            }
            NativeGuiRequest::PackagesList => {
                let data = exec_op_value(&ffi, GuiOpCode::PackagesList, &[]);
                NativeGuiResponse::PackagesList { data }
            }
            NativeGuiRequest::MenuList { include_disabled } => {
                let items = match ffi.read_menu_list(include_disabled) {
                    Ok(native) => native
                        .into_iter()
                        .map(|m| {
                            let shortcut_display =
                                unbound_editor_ui::shortcuts::format_menu_shortcut_chord(
                                    m.shortcut_modifiers,
                                    m.shortcut_key,
                                );
                            unbound_editor_ui::state::DynamicMenuItem {
                                path: m.path,
                                display_label: m.display_label,
                                priority: m.priority,
                                enabled: m.enabled,
                                checked: m.checked,
                                is_builtin: m.is_builtin,
                                shortcut_modifiers: m.shortcut_modifiers,
                                shortcut_key: m.shortcut_key,
                                shortcut_display,
                            }
                        })
                        .collect(),
                    Err(_) => Vec::new(),
                };
                NativeGuiResponse::DynamicMenus { items }
            }
            NativeGuiRequest::PrefabOverrides { go_id } => {
                let mut w = BinOpWriter::new();
                w.write_str(&go_id);
                let data = exec_op_value(&ffi, GuiOpCode::PrefabOverridesGet, &w.finish());
                let overrides = parse_prefab_overrides(go_id.clone(), &data);
                NativeGuiResponse::PrefabOverrides { go_id, overrides }
            }
            NativeGuiRequest::AssetInfo { path } => {
                let mut w = BinOpWriter::new();
                w.write_str(&path);
                let info = exec_op_value(&ffi, GuiOpCode::AssetInfo, &w.finish());
                NativeGuiResponse::AssetInfo { path, info }
            }
            NativeGuiRequest::AssetProperties { path } => {
                let mut w = BinOpWriter::new();
                w.write_str(&path);
                let data = exec_op_value(&ffi, GuiOpCode::AssetPropertyGet, &w.finish());
                NativeGuiResponse::AssetProperties {
                    path,
                    props: parse_serialized_props(&data),
                }
            }
            NativeGuiRequest::ImporterGet { path } => {
                let result = ffi.read_importer(&path).map_err(|e| format!("{e:#}"));
                NativeGuiResponse::ImporterData { path, result }
            }
            NativeGuiRequest::AssetCustomGui {
                path,
                instance_id,
                view_width,
            } => {
                let ids = [instance_id];
                let stream = match ffi.read_inspector_custom_gui(&ids, view_width) {
                    Ok(raw) => convert_native_gui_stream(raw),
                    Err(err) => {
                        tracing::warn!("native asset custom inspector read failed: {err:#}");
                        GuiStreamSnapshot::default()
                    }
                };
                NativeGuiResponse::AssetCustomGui { path, stream }
            }
            NativeGuiRequest::AssetCustomGuiEvents {
                path,
                instance_id,
                view_width,
                events,
            } => {
                let ids = [instance_id];
                let native_events = convert_gui_events_to_native(events);
                let stream = match ffi.dispatch_inspector_custom_gui_events(
                    &ids,
                    view_width,
                    &native_events,
                ) {
                    Ok(raw) => convert_native_gui_stream(raw),
                    Err(err) => {
                        tracing::warn!("native asset custom inspector events failed: {err:#}");
                        GuiStreamSnapshot::default()
                    }
                };
                NativeGuiResponse::AssetCustomGui { path, stream }
            }
            NativeGuiRequest::ShaderListGet => {
                let data = exec_op_value(&ffi, GuiOpCode::ShaderListGet, &[]);
                let shaders = data
                    .get("shaders")
                    .and_then(|v| v.as_array())
                    .map(|arr| {
                        arr.iter()
                            .filter_map(|item| {
                                Some(NativeShaderInfo {
                                    name: item.get("name")?.as_str()?.to_string(),
                                    supported: item
                                        .get("supported")
                                        .and_then(|b| b.as_bool())
                                        .unwrap_or(true),
                                    hidden: item
                                        .get("hidden")
                                        .and_then(|b| b.as_bool())
                                        .unwrap_or(false),
                                })
                            })
                            .collect()
                    })
                    .unwrap_or_default();
                NativeGuiResponse::ShaderList { shaders }
            }
            NativeGuiRequest::AssetPreviewUpdate {
                path,
                width,
                height,
                yaw,
                pitch,
                zoom,
                primitive_shape,
                light_enabled,
                wireframe,
            } => {
                let mut w = BinOpWriter::new();
                w.write_str(&path)
                    .write_i32(width.clamp(64, 1024) as i32)
                    .write_i32(height.clamp(64, 1024) as i32)
                    .write_f32(yaw)
                    .write_f32(pitch)
                    .write_f32(zoom)
                    .write_i32(primitive_shape)
                    .write_bool(light_enabled)
                    .write_bool(wireframe);
                let data = exec_op_value(&ffi, GuiOpCode::AssetPreviewUpdate, &w.finish());
                let info = NativeAssetPreviewInfo {
                    kind: data
                        .get("kind")
                        .and_then(|v| v.as_str())
                        .unwrap_or("none")
                        .to_string(),
                    texture_handle: data
                        .get("textureHandle")
                        .and_then(|v| v.as_i64())
                        .map(|h| h as u64)
                        .unwrap_or(0),
                    width: data.get("width").and_then(|v| v.as_u64()).unwrap_or(0) as u32,
                    height: data.get("height").and_then(|v| v.as_u64()).unwrap_or(0) as u32,
                    mip_count: data.get("mipCount").and_then(|v| v.as_u64()).unwrap_or(1) as u32,
                    format_name: data
                        .get("formatName")
                        .and_then(|v| v.as_str())
                        .unwrap_or("")
                        .to_string(),
                    memory_bytes: data
                        .get("memoryBytes")
                        .and_then(|v| v.as_u64())
                        .unwrap_or(0),
                    vertex_count: data
                        .get("vertexCount")
                        .and_then(|v| v.as_u64())
                        .unwrap_or(0) as u32,
                    triangle_count: data
                        .get("triangleCount")
                        .and_then(|v| v.as_u64())
                        .unwrap_or(0) as u32,
                    submesh_count: data
                        .get("submeshCount")
                        .and_then(|v| v.as_u64())
                        .unwrap_or(0) as u32,
                    bounds_size: [
                        data.get("boundsX").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32,
                        data.get("boundsY").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32,
                        data.get("boundsZ").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32,
                    ],
                };
                NativeGuiResponse::AssetPreviewUpdated { path, info }
            }
            NativeGuiRequest::AudioPreviewWaveform { path, bins } => {
                let mut w = BinOpWriter::new();
                w.write_str(&path).write_i32(bins.clamp(32, 512) as i32);
                let data = exec_op_value(&ffi, GuiOpCode::AudioPreviewWaveform, &w.finish());
                let mins = data
                    .get("mins")
                    .and_then(|v| v.as_array())
                    .map(|arr| {
                        arr.iter()
                            .map(|x| x.as_f64().unwrap_or(0.0) as f32)
                            .collect()
                    })
                    .unwrap_or_default();
                let maxs = data
                    .get("maxs")
                    .and_then(|v| v.as_array())
                    .map(|arr| {
                        arr.iter()
                            .map(|x| x.as_f64().unwrap_or(0.0) as f32)
                            .collect()
                    })
                    .unwrap_or_default();
                let waveform = NativeAudioWaveform {
                    path: data
                        .get("path")
                        .and_then(|v| v.as_str())
                        .unwrap_or(&path)
                        .to_string(),
                    duration: data.get("duration").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32,
                    channels: data.get("channels").and_then(|v| v.as_i64()).unwrap_or(0) as i32,
                    frequency: data.get("frequency").and_then(|v| v.as_i64()).unwrap_or(0) as i32,
                    samples: data.get("samples").and_then(|v| v.as_i64()).unwrap_or(0) as i32,
                    load_type: data
                        .get("loadType")
                        .and_then(|v| v.as_str())
                        .unwrap_or("")
                        .to_string(),
                    file_size_bytes: data
                        .get("fileSizeBytes")
                        .and_then(|v| v.as_u64())
                        .unwrap_or(0),
                    mins,
                    maxs,
                };
                NativeGuiResponse::AudioWaveform { waveform }
            }
            NativeGuiRequest::AudioPreviewPlayStop {
                action,
                path,
                looping,
            } => {
                let mut w = BinOpWriter::new();
                w.write_u8(action)
                    .write_opt_str(path.as_deref())
                    .write_bool(looping);
                let data = exec_op_value(&ffi, GuiOpCode::AudioPreviewPlayStop, &w.finish());
                let playback = NativeAudioPlaybackState {
                    path: data
                        .get("path")
                        .and_then(|v| v.as_str())
                        .unwrap_or("")
                        .to_string(),
                    is_playing: data
                        .get("isPlaying")
                        .and_then(|v| v.as_bool())
                        .unwrap_or(false),
                    is_paused: data
                        .get("isPaused")
                        .and_then(|v| v.as_bool())
                        .unwrap_or(false),
                    looping: data.get("loop").and_then(|v| v.as_bool()).unwrap_or(false),
                    time: data.get("time").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32,
                    duration: data.get("duration").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32,
                };
                NativeGuiResponse::AudioPlayback { playback }
            }
            NativeGuiRequest::AssetFind {
                query_id,
                query,
                asset_type,
                limit,
            } => {
                let mut w = BinOpWriter::new();
                w.write_opt_str(query.as_deref())
                    .write_opt_str(asset_type.as_deref())
                    .write_i32(limit.min(i32::MAX as usize) as i32);
                let data = exec_op_value(&ffi, GuiOpCode::AssetFind, &w.finish());
                NativeGuiResponse::AssetFind {
                    query_id,
                    results: parse_assets(&data),
                }
            }
            NativeGuiRequest::AssetSubAssetsGet { path } => {
                let mut w = BinOpWriter::new();
                w.write_str(&path);
                let data = exec_op_value(&ffi, GuiOpCode::AssetSubAssetsGet, &w.finish());
                let sub_assets = data
                    .get("subAssets")
                    .and_then(|v| v.as_array())
                    .map(|arr| {
                        arr.iter()
                            .map(|item| SubAssetEntry {
                                name: item
                                    .get("name")
                                    .and_then(|x| x.as_str())
                                    .unwrap_or("")
                                    .to_string(),
                                type_name: item
                                    .get("typeName")
                                    .and_then(|x| x.as_str())
                                    .unwrap_or("")
                                    .to_string(),
                                short_type: item
                                    .get("shortType")
                                    .and_then(|x| x.as_str())
                                    .unwrap_or("")
                                    .to_string(),
                                instance_id: item
                                    .get("instanceId")
                                    .and_then(|x| x.as_i64())
                                    .unwrap_or(0)
                                    as i32,
                                local_file_id: item
                                    .get("localFileId")
                                    .and_then(|x| x.as_i64())
                                    .unwrap_or(0),
                                object_id: item
                                    .get("objectId")
                                    .and_then(|x| x.as_str())
                                    .unwrap_or("")
                                    .to_string(),
                                asset_path: item
                                    .get("assetPath")
                                    .and_then(|x| x.as_str())
                                    .unwrap_or(&path)
                                    .to_string(),
                            })
                            .collect()
                    })
                    .unwrap_or_default();
                NativeGuiResponse::AssetSubAssets { path, sub_assets }
            }
            NativeGuiRequest::AssetThumbnailRender {
                path,
                sub_asset_id,
                size,
                epoch,
            } => {
                let mut w = BinOpWriter::new();
                w.write_str(&path)
                    .write_i32(sub_asset_id)
                    .write_i32(size.clamp(32, 256) as i32);
                let data = exec_op_value(&ffi, GuiOpCode::AssetThumbnailRender, &w.finish());
                let result = unbound_runtime::editor_gui_ffi::NativeThumbnailResult {
                    path: data
                        .get("path")
                        .and_then(|v| v.as_str())
                        .unwrap_or(&path)
                        .to_string(),
                    sub_asset_id: data
                        .get("subAssetId")
                        .and_then(|v| v.as_i64())
                        .unwrap_or(i64::from(sub_asset_id))
                        as i32,
                    kind: data
                        .get("kind")
                        .and_then(|v| v.as_str())
                        .unwrap_or("icon")
                        .to_string(),
                    texture_handle: data
                        .get("textureHandle")
                        .and_then(|v| v.as_i64())
                        .map(|h| h as u64)
                        .unwrap_or(0),
                    width: data.get("width").and_then(|v| v.as_u64()).unwrap_or(0) as u32,
                    height: data.get("height").and_then(|v| v.as_u64()).unwrap_or(0) as u32,
                    is_render_target: data
                        .get("isRenderTarget")
                        .and_then(|v| v.as_bool())
                        .unwrap_or(false),
                };
                NativeGuiResponse::AssetThumbnailRendered { result, epoch }
            }
            NativeGuiRequest::AnimationClipGet { path } => {
                let mut w = BinOpWriter::new();
                w.write_str(&path);
                let data = exec_op_value(&ffi, GuiOpCode::AnimationClipGet, &w.finish());
                NativeGuiResponse::AnimationClip { path, data }
            }
            NativeGuiRequest::AnimatorControllerInspect { path } => {
                let mut w = BinOpWriter::new();
                w.write_str(&path);
                let data = exec_op_value(&ffi, GuiOpCode::AnimatorControllerInspect, &w.finish());
                NativeGuiResponse::AnimatorController { path, data }
            }
            NativeGuiRequest::SceneValidate => {
                let report = exec_op_value(&ffi, GuiOpCode::SceneValidate, &[]);
                NativeGuiResponse::SceneValidate { report }
            }
            NativeGuiRequest::NavMeshState => {
                let data = exec_op_value(&ffi, GuiOpCode::NavMeshGet, &[]);
                NativeGuiResponse::NavMeshState {
                    data: parse_navmesh_state(&data),
                }
            }
            NativeGuiRequest::LightingState => {
                let data = exec_op_value(&ffi, GuiOpCode::LightingStateGet, &[]);
                NativeGuiResponse::LightingState {
                    data: parse_lighting_state(&data),
                }
            }
            NativeGuiRequest::LightExplorerState => {
                let data = exec_op_value(&ffi, GuiOpCode::LightExplorerGet, &[]);
                NativeGuiResponse::LightExplorerState {
                    data: parse_light_explorer_state(&data),
                }
            }
            NativeGuiRequest::AudioMixerState => {
                let data = exec_op_value(&ffi, GuiOpCode::AudioMixerStateGet, &[]);
                NativeGuiResponse::AudioMixerState {
                    data: parse_audio_mixer_state(&data),
                }
            }
            NativeGuiRequest::PhysicsDebugStats => {
                let data = exec_op_value(&ffi, GuiOpCode::PhysicsDebugStatsGet, &[]);
                NativeGuiResponse::PhysicsDebugStats {
                    data: parse_physics_debug_stats(&data),
                }
            }
            NativeGuiRequest::OcclusionState => {
                let data = exec_op_value(&ffi, GuiOpCode::OcclusionStateGet, &[]);
                NativeGuiResponse::OcclusionState {
                    data: parse_occlusion_state(&data),
                }
            }
        }
    }

    fn poll_watch_and_compile(&mut self) {
        if self.pending.is_some() || self.should_quit {
            return;
        }
        let is_playing = matches!(
            self.mcp.shared().phase(),
            SessionPhase::Play | SessionPhase::Paused
        );
        let (compile_req, reload_req) = self.game.take_pending_compile_request();
        let watched = if self.watch {
            self.game.poll_watcher_changes()
        } else {
            None
        };

        let scripts_changed = watched
            .as_ref()
            .is_some_and(|c| !c.scripts.is_empty() || c.graph);
        let content_changed = watched.as_ref().is_some_and(|c| !c.content.is_empty());

        if content_changed && !is_playing {
            if let Ok(ffi) = self.game.editor_gui_ffi() {
                let _ = ffi.execute_op(GuiOpCode::AssetRefresh, &[]);
            }
            if let Some(bridge) = self.gui_bridge.as_ref() {
                bridge.bump_asset_revision();
            }
        }

        if (scripts_changed || compile_req || reload_req) && !is_playing {
            let _ = self.run_compile_and_reload(true, reload_req);
        }
    }

    fn advance_pending_after_frame(&mut self) {
        let Some(op) = self.pending.take() else {
            return;
        };
        match op {
            PendingOp::WaitFrames {
                mut remaining,
                started_frame,
                reply,
            } => {
                remaining = remaining.saturating_sub(1);
                if remaining == 0 {
                    let current = self.game.frame_count();
                    self.sync_status_from_managed();
                    let _ = reply.send(ToolOutput::Json(json!({
                        "waitedFrames": current.saturating_sub(started_frame),
                        "frameCount": current,
                    })));
                } else {
                    self.pending = Some(PendingOp::WaitFrames {
                        remaining,
                        started_frame,
                        reply,
                    });
                }
            }
            PendingOp::InputFrames {
                mut remaining,
                summary,
                reply,
            } => {
                remaining = remaining.saturating_sub(1);
                if remaining == 0 {
                    self.sync_status_from_managed();
                    let _ = reply.send(ToolOutput::Json(summary));
                } else {
                    self.pending = Some(PendingOp::InputFrames {
                        remaining,
                        summary,
                        reply,
                    });
                }
            }
            PendingOp::PlayStep {
                mut remaining,
                reply,
            } => {
                remaining = remaining.saturating_sub(1);
                if remaining == 0 {
                    self.sync_status_from_managed();
                    let _ = reply.send(ToolOutput::Json(json!({
                        "stepped": true,
                        "frameCount": self.game.frame_count(),
                        "isPaused": self.mcp.shared().snapshot().is_paused,
                    })));
                } else {
                    // Request one more step on the managed side before the next frame.
                    let _ = self.exec_managed_raw("play_step", json!({}));
                    self.pending = Some(PendingOp::PlayStep { remaining, reply });
                }
            }
            PendingOp::NativePlayStep {
                mut remaining,
                label,
                refresh,
            } => {
                remaining = remaining.saturating_sub(1);
                if remaining == 0 {
                    self.sync_status_from_managed();
                    if let Some(bridge) = self.gui_bridge.as_ref() {
                        bridge.push_native_response(NativeGuiResponse::CommandApplied {
                            label,
                            refresh,
                            error: None,
                        });
                    }
                } else {
                    if let Ok(ffi) = self.game.editor_gui_ffi() {
                        let _ = ffi.execute_op(GuiOpCode::PlayStep, &[]);
                    }
                    self.pending = Some(PendingOp::NativePlayStep {
                        remaining,
                        label,
                        refresh,
                    });
                }
            }
            PendingOp::WaitFor {
                kind,
                args,
                after_console_seq,
                deadline,
                max_frames,
                mut frames_waited,
                reply,
            } => {
                frames_waited += 1;
                match self.evaluate_wait_for(&kind, &args, after_console_seq) {
                    Ok(Some(match_val)) => {
                        self.sync_status_from_managed();
                        let _ = reply.send(ToolOutput::Json(json!({
                            "matched": true,
                            "kind": kind,
                            "framesWaited": frames_waited,
                            "match": match_val,
                        })));
                    }
                    Ok(None) => {
                        if frames_waited >= max_frames || Instant::now() >= deadline {
                            let _ = reply.send(ToolOutput::Error {
                                code: "timeout".into(),
                                message: format!(
                                    "wait_for '{kind}' did not match within {frames_waited} frame(s)."
                                ),
                                stack_trace: None,
                                phase: self.mcp.shared().phase().as_str().into(),
                                details: Some(json!({ "framesWaited": frames_waited })),
                            });
                        } else {
                            self.pending = Some(PendingOp::WaitFor {
                                kind,
                                args,
                                after_console_seq,
                                deadline,
                                max_frames,
                                frames_waited,
                                reply,
                            });
                        }
                    }
                    Err(err_output) => {
                        let _ = reply.send(err_output);
                    }
                }
            }
        }
    }

    fn handle_command(&mut self, cmd: McpCommand) {
        let McpCommand {
            tool,
            arguments,
            reply,
        } = cmd;

        match tool.as_str() {
            "wait_frames" => {
                let frames = arguments
                    .get("frames")
                    .and_then(|v| v.as_u64())
                    .unwrap_or(1)
                    .clamp(1, 10_000) as u32;
                self.pending = Some(PendingOp::WaitFrames {
                    remaining: frames,
                    started_frame: self.game.frame_count(),
                    reply,
                });
            }
            "wait_for" => self.start_wait_for(arguments, reply),
            "input_mouse" => self.handle_input_mouse(arguments, reply),
            "input_key" => self.handle_input_key(arguments, reply),
            "input_text" => self.handle_input_text(arguments, reply),
            "scripts_compile" => {
                let reload = arguments
                    .get("reload")
                    .and_then(|v| v.as_bool())
                    .unwrap_or(true);
                let force = arguments
                    .get("force")
                    .and_then(|v| v.as_bool())
                    .unwrap_or(false);
                let out = self.run_compile_and_reload(reload, force);
                let _ = reply.send(out);
            }
            "script_create" => {
                let out = self.handle_script_create(&arguments);
                self.sync_status_from_managed();
                let _ = reply.send(out);
            }
            "asset_references_find" => {
                let out = self.handle_asset_references_find(&arguments);
                let _ = reply.send(out);
            }
            "tests_run" => self.spawn_tests_run(arguments, reply),
            "build" => self.spawn_build_command(arguments, reply),
            "play_enter" => {
                self.set_phase(SessionPhase::EnteringPlay);
                let out = self.exec_managed_tool(&tool, &arguments);
                self.sync_status_from_managed();
                if let Some(bridge) = self.gui_bridge.as_ref() {
                    bridge.bump_mutation_revision();
                }
                let _ = reply.send(out);
            }
            "play_stop" => {
                self.set_phase(SessionPhase::ExitingPlay);
                let out = self.exec_managed_tool(&tool, &arguments);
                self.sync_status_from_managed();
                if let Some(bridge) = self.gui_bridge.as_ref() {
                    bridge.bump_mutation_revision();
                }
                let _ = reply.send(out);
            }
            "play_step" => {
                let frames = arguments
                    .get("frames")
                    .and_then(|v| v.as_u64())
                    .unwrap_or(1)
                    .clamp(1, 1000) as u32;
                let out = self.exec_managed_tool("play_step", &arguments);
                match out {
                    ToolOutput::Error { .. } => {
                        let _ = reply.send(out);
                    }
                    _ => {
                        self.pending = Some(PendingOp::PlayStep {
                            remaining: frames,
                            reply,
                        });
                    }
                }
            }
            "session_close" => {
                let out = self.exec_managed_tool("session_close", &arguments);
                let closed = matches!(
                    &out,
                    ToolOutput::Json(v) if v.get("closed").and_then(|c| c.as_bool()) == Some(true)
                );
                if closed {
                    self.set_phase(SessionPhase::ShuttingDown);
                    if let Some(renderer) = self.headless_renderer.as_mut() {
                        renderer.flush_caches();
                    }
                    self.should_quit = true;
                }
                let _ = reply.send(out);
            }
            _ => {
                let out = self.exec_managed_tool(&tool, &arguments);
                let is_inspector_only_mutation = matches!(
                    tool.as_str(),
                    "transform_set"
                        | "rect_transform_set"
                        | "property_set"
                        | "material_set"
                        | "light_configure"
                        | "camera_configure"
                        | "audio_source_set"
                        | "collider_configure"
                        | "rigidbody_configure"
                        | "particle_system_set"
                        | "component_copy_values"
                        | "asset_property_set"
                );
                let is_structural_mutation = matches!(
                    tool.as_str(),
                    "play_pause"
                        | "play_resume"
                        | "scene_new"
                        | "scene_open"
                        | "scene_close"
                        | "scene_set_active"
                        | "scene_save"
                        | "scene_save_as"
                        | "scene_save_all"
                        | "editor_selection_set"
                        | "undo"
                        | "redo"
                        | "gameobject_create"
                        | "gameobject_delete"
                        | "gameobject_duplicate"
                        | "gameobject_modify"
                        | "component_add"
                        | "component_remove"
                        | "component_set_enabled"
                        | "component_reorder"
                        | "prefab_instantiate"
                        | "prefab_create"
                        | "importer_set"
                        | "project_settings_set"
                        | "sprite_slice_set"
                        | "batch_execute"
                        | "ui_create"
                        | "render_settings_set"
                        | "tilemap_create"
                        | "tilemap_set_tiles"
                        | "physics_settings_set"
                        | "asmdef_create"
                        | "tags_layers_set"
                        | "build_settings_set"
                        | "quality_settings_set"
                        | "player_settings_set"
                        | "audio_import_set"
                        | "prefab_override_apply"
                        | "prefab_override_revert"
                        | "prefab_unpack"
                        | "navmesh_bake"
                        | "navmesh_clear"
                        | "navmesh_settings_set"
                        | "scriptable_object_create"
                        | "scriptable_object_set"
                        | "material_create"
                        | "undo_redo"
                        | "terrain_create"
                        | "terrain_heights_set"
                        | "terrain_layers_set"
                        | "physics_material_create"
                        | "sprite_atlas_create"
                        | "sprite_atlas_configure"
                );
                let is_scene_mutation = is_structural_mutation || is_inspector_only_mutation;
                let is_status_sync_only =
                    matches!(
                        tool.as_str(),
                        "editor_camera_set"
                            | "editor_camera_focus"
                            | "editor_tool_set"
                            | "undo_begin_group"
                            | "undo_end_group"
                    ) || (matches!(
                        self.mcp.shared().phase(),
                        SessionPhase::Play | SessionPhase::Paused
                    ) && matches!(tool.as_str(), "scene_find" | "scene_hierarchy"));

                if is_scene_mutation || is_status_sync_only {
                    self.sync_status_from_managed();
                }
                if let Some(bridge) = self.gui_bridge.as_ref() {
                    if is_structural_mutation {
                        bridge.bump_mutation_revision();
                    } else if is_inspector_only_mutation {
                        bridge.bump_inspector_revision();
                    }
                }
                if matches!(
                    tool.as_str(),
                    "asset_create"
                        | "asset_copy"
                        | "asset_move"
                        | "asset_delete"
                        | "asset_refresh"
                        | "asset_reimport"
                        | "prefab_create"
                        | "animator_controller_create"
                        | "script_create"
                        | "scriptable_object_create"
                        | "sprite_atlas_create"
                        | "sprite_atlas_configure"
                        | "physics_material_create"
                        | "material_create"
                        | "terrain_create"
                        | "asmdef_create"
                ) && let Some(bridge) = self.gui_bridge.as_ref()
                {
                    bridge.bump_asset_revision();
                }
                let _ = reply.send(out);
            }
        }
    }

    fn start_wait_for(&mut self, args: Value, reply: SyncSender<ToolOutput>) {
        let Some(kind) = args
            .get("kind")
            .and_then(|v| v.as_str())
            .map(|s| s.to_ascii_lowercase())
        else {
            let _ = reply.send(ToolOutput::Error {
                code: "invalid_argument".into(),
                message: "wait_for requires string parameter 'kind' ('object_exists' | 'object_missing' | 'property' | 'console_log').".into(),
                stack_trace: None,
                phase: self.mcp.shared().phase().as_str().into(),
                details: None,
            });
            return;
        };

        let timeout_ms = args
            .get("timeoutMs")
            .and_then(|v| v.as_u64())
            .unwrap_or(5_000)
            .clamp(10, 120_000);
        let max_frames = args
            .get("maxFrames")
            .and_then(|v| v.as_u64())
            .unwrap_or(600)
            .clamp(1, 60_000) as u32;
        let include_existing_logs = args
            .get("includeExisting")
            .and_then(|v| v.as_bool())
            .unwrap_or(true);
        let after_console_seq = if include_existing_logs {
            0
        } else {
            self.mcp.shared().latest_console_seq()
        };

        match self.evaluate_wait_for(&kind, &args, after_console_seq) {
            Ok(Some(match_val)) => {
                self.sync_status_from_managed();
                let _ = reply.send(ToolOutput::Json(json!({
                    "matched": true,
                    "kind": kind,
                    "framesWaited": 0,
                    "match": match_val,
                })));
            }
            Ok(None) => {
                self.pending = Some(PendingOp::WaitFor {
                    kind,
                    args,
                    after_console_seq,
                    deadline: Instant::now() + Duration::from_millis(timeout_ms),
                    max_frames,
                    frames_waited: 0,
                    reply,
                });
            }
            Err(err_output) => {
                let _ = reply.send(err_output);
            }
        }
    }

    fn evaluate_wait_for(
        &self,
        kind: &str,
        args: &Value,
        after_console_seq: u64,
    ) -> std::result::Result<Option<Value>, ToolOutput> {
        if kind == "console_log" {
            let pattern = args
                .get("pattern")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty());
            let use_regex = args.get("regex").and_then(|v| v.as_bool()).unwrap_or(false);
            let levels: Option<Vec<ConsoleLevel>> =
                args.get("levels").and_then(|v| v.as_array()).map(|arr| {
                    arr.iter()
                        .filter_map(|item| item.as_str().and_then(ConsoleLevel::parse))
                        .collect()
                });
            match self.mcp.shared().matches_console_since(
                after_console_seq,
                levels.as_deref(),
                pattern,
                use_regex,
            ) {
                Ok(Some(entry)) => Ok(Some(serde_json::to_value(entry).unwrap_or(Value::Null))),
                Ok(None) => Ok(None),
                Err(msg) => Err(ToolOutput::Error {
                    code: "invalid_argument".into(),
                    message: msg,
                    stack_trace: None,
                    phase: self.mcp.shared().phase().as_str().into(),
                    details: None,
                }),
            }
        } else {
            let out = self.exec_managed_tool("_wait_for_probe", args);
            match out {
                ToolOutput::Json(val) => {
                    if val.get("satisfied").and_then(|v| v.as_bool()) == Some(true) {
                        Ok(Some(val))
                    } else {
                        Ok(None)
                    }
                }
                ToolOutput::Error { .. } => Err(out),
                _ => Ok(None),
            }
        }
    }

    fn handle_input_mouse(&mut self, args: Value, reply: SyncSender<ToolOutput>) {
        let Some(action) = args
            .get("action")
            .and_then(|v| v.as_str())
            .map(|s| s.to_ascii_lowercase())
        else {
            let _ = reply.send(self.error_out(
                "invalid_argument",
                "input_mouse requires 'action' ('move' | 'down' | 'up' | 'click' | 'drag' | 'scroll').",
            ));
            return;
        };
        let button = args.get("button").and_then(|v| v.as_u64()).unwrap_or(0) as u8;
        let x = args.get("x").and_then(|v| v.as_f64()).map(|v| v as f32);
        let y = args.get("y").and_then(|v| v.as_f64()).map(|v| v as f32);

        let frames_to_run = match action.as_str() {
            "move" => {
                let (Some(mx), Some(my)) = (x, y) else {
                    let _ =
                        reply.send(self.error_out(
                            "invalid_argument",
                            "input_mouse move requires 'x' and 'y'.",
                        ));
                    return;
                };
                self.game.inject_mouse_move(0, mx, my);
                1
            }
            "down" => {
                if let (Some(mx), Some(my)) = (x, y) {
                    self.game.inject_mouse_move(0, mx, my);
                }
                self.game.inject_mouse_button(0, button, true);
                1
            }
            "up" => {
                if let (Some(mx), Some(my)) = (x, y) {
                    self.game.inject_mouse_move(0, mx, my);
                }
                self.game.inject_mouse_button(0, button, false);
                1
            }
            "click" => {
                if let (Some(mx), Some(my)) = (x, y) {
                    self.game.inject_mouse_move(0, mx, my);
                }
                self.game.inject_mouse_button(0, button, true);
                self.game.inject_mouse_button(1, button, false);
                2
            }
            "drag" => {
                let (Some(sx), Some(sy)) = (x, y) else {
                    let _ = reply.send(self.error_out(
                        "invalid_argument",
                        "input_mouse drag requires start 'x' and 'y'.",
                    ));
                    return;
                };
                let (Some(ex), Some(ey)) = (
                    args.get("toX").and_then(|v| v.as_f64()).map(|v| v as f32),
                    args.get("toY").and_then(|v| v.as_f64()).map(|v| v as f32),
                ) else {
                    let _ = reply.send(self.error_out(
                        "invalid_argument",
                        "input_mouse drag requires 'toX' and 'toY'.",
                    ));
                    return;
                };
                let steps = args
                    .get("steps")
                    .and_then(|v| v.as_u64())
                    .unwrap_or(5)
                    .clamp(1, 120) as u32;
                self.game.inject_mouse_move(0, sx, sy);
                self.game.inject_mouse_button(0, button, true);
                for s in 1..=steps {
                    let t = s as f32 / steps as f32;
                    let ix = sx + (ex - sx) * t;
                    let iy = sy + (ey - sy) * t;
                    self.game.inject_mouse_move(s, ix, iy);
                }
                self.game.inject_mouse_button(steps + 1, button, false);
                steps + 2
            }
            "scroll" => {
                let dx = args.get("deltaX").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32;
                let dy = args.get("deltaY").and_then(|v| v.as_f64()).unwrap_or(0.0) as f32;
                if let (Some(mx), Some(my)) = (x, y) {
                    self.game.inject_mouse_move(0, mx, my);
                }
                self.game.inject_mouse_scroll(0, dx, dy);
                1
            }
            other => {
                let _ = reply.send(self.error_out(
                    "invalid_argument",
                    &format!("Unknown input_mouse action '{other}'."),
                ));
                return;
            }
        };

        self.pending = Some(PendingOp::InputFrames {
            remaining: frames_to_run,
            summary: json!({
                "ok": true,
                "action": action,
                "frames": frames_to_run,
            }),
            reply,
        });
    }

    fn handle_input_key(&mut self, args: Value, reply: SyncSender<ToolOutput>) {
        let Some(action) = args
            .get("action")
            .and_then(|v| v.as_str())
            .map(|s| s.to_ascii_lowercase())
        else {
            let _ = reply.send(self.error_out(
                "invalid_argument",
                "input_key requires 'action' ('down' | 'up' | 'press').",
            ));
            return;
        };
        let Some(key) = args.get("key").and_then(|v| v.as_str()) else {
            let _ =
                reply.send(self.error_out("invalid_argument", "input_key requires 'key' name."));
            return;
        };
        let hold_frames = args
            .get("holdFrames")
            .and_then(|v| v.as_u64())
            .unwrap_or(1)
            .clamp(1, 120) as u32;

        let frames_to_run = match action.as_str() {
            "down" => {
                if let Err(e) = self.game.inject_key(0, key, true) {
                    let _ = reply.send(self.error_out("invalid_argument", &e.to_string()));
                    return;
                }
                1
            }
            "up" => {
                if let Err(e) = self.game.inject_key(0, key, false) {
                    let _ = reply.send(self.error_out("invalid_argument", &e.to_string()));
                    return;
                }
                1
            }
            "press" => {
                if let Err(e) = self.game.inject_key(0, key, true) {
                    let _ = reply.send(self.error_out("invalid_argument", &e.to_string()));
                    return;
                }
                if let Err(e) = self.game.inject_key(hold_frames, key, false) {
                    let _ = reply.send(self.error_out("invalid_argument", &e.to_string()));
                    return;
                }
                hold_frames + 1
            }
            other => {
                let _ = reply.send(self.error_out(
                    "invalid_argument",
                    &format!("Unknown input_key action '{other}'."),
                ));
                return;
            }
        };

        self.pending = Some(PendingOp::InputFrames {
            remaining: frames_to_run,
            summary: json!({
                "ok": true,
                "action": action,
                "key": key,
                "frames": frames_to_run,
            }),
            reply,
        });
    }

    fn handle_input_text(&mut self, args: Value, reply: SyncSender<ToolOutput>) {
        let Some(text) = args.get("text").and_then(|v| v.as_str()) else {
            let _ = reply
                .send(self.error_out("invalid_argument", "input_text requires string 'text'."));
            return;
        };
        self.game.inject_text(0, text);
        self.pending = Some(PendingOp::InputFrames {
            remaining: 1,
            summary: json!({
                "ok": true,
                "text": text,
                "frames": 1,
            }),
            reply,
        });
    }

    fn run_compile_and_reload(&mut self, reload: bool, force: bool) -> ToolOutput {
        let prev_phase = self.mcp.shared().phase();
        self.set_phase(SessionPhase::Compiling);
        self.mcp.shared().update_snapshot(|snap| {
            snap.compile.status = "compiling".into();
        });

        // Drain any already-queued watcher notifications or script-requested compile flags so a
        // manual scripts_compile is not immediately followed by a redundant cached watcher compile.
        if self.watch {
            let _ = self.game.poll_watcher_changes();
        }
        let _ = self.game.take_pending_compile_request();

        let result = self.game.edit_compile_and_reload(reload, force);
        if self.watch {
            let _ = self.game.poll_watcher_changes();
        }
        let _ = self.game.take_pending_compile_request();
        match result {
            Ok(val) => {
                let error_count =
                    val.get("errorCount").and_then(|v| v.as_u64()).unwrap_or(0) as usize;
                let warning_count = val
                    .get("warningCount")
                    .and_then(|v| v.as_u64())
                    .unwrap_or(0) as usize;
                let duration_ms = val.get("durationMs").and_then(|v| v.as_u64()).unwrap_or(0);
                let diagnostics: Vec<CompileDiagnostic> = val
                    .get("diagnostics")
                    .and_then(|v| serde_json::from_value(v.clone()).ok())
                    .unwrap_or_default();

                self.mcp.shared().update_snapshot(|snap| {
                    snap.compile = CompileState {
                        status: if error_count > 0 {
                            "failed".into()
                        } else {
                            "succeeded".into()
                        },
                        error_count,
                        warning_count,
                        diagnostics,
                        last_duration_ms: duration_ms,
                    };
                });
                self.sync_status_from_managed();
                if self.mcp.shared().phase().is_busy() {
                    self.set_phase(prev_phase);
                }
                ToolOutput::Json(val)
            }
            Err(e) => {
                self.mcp.shared().update_snapshot(|snap| {
                    snap.compile.status = "failed".into();
                });
                self.sync_status_from_managed();
                if self.mcp.shared().phase().is_busy() {
                    self.set_phase(prev_phase);
                }
                self.error_out("compile_failed", &format!("{e:#}"))
            }
        }
    }

    fn spawn_tests_run(&self, args: Value, reply: SyncSender<ToolOutput>) {
        let mode = args
            .get("mode")
            .and_then(|v| v.as_str())
            .unwrap_or("EditMode")
            .to_string();
        let platform = match mode.to_ascii_lowercase().as_str() {
            "editmode" | "editor" => "EditMode".to_string(),
            "playmode" | "play" => "PlayMode".to_string(),
            other => {
                let _ = reply.send(self.error_out(
                    "invalid_argument",
                    &format!("tests_run 'mode' must be 'EditMode' or 'PlayMode', got '{other}'."),
                ));
                return;
            }
        };

        let filter = args
            .get("filter")
            .and_then(|v| v.as_str())
            .map(|s| s.to_string());
        let category = args
            .get("category")
            .and_then(|v| v.as_str())
            .map(|s| s.to_string());
        let assembly_names = args
            .get("assemblyNames")
            .and_then(|v| v.as_str())
            .map(|s| s.to_string());

        let project_root = self.project_root.clone();
        let unbound_dir = self.unbound_dir.clone();
        let target = self.target.clone();
        let phase_str = self.mcp.shared().phase().as_str().to_string();

        if let Err(e) = std::thread::Builder::new()
            .name("unbound-mcp-tests".into())
            .spawn(move || {
                let out = run_tests_subprocess(
                    &project_root,
                    &unbound_dir,
                    &target,
                    &platform,
                    filter.as_deref(),
                    category.as_deref(),
                    assembly_names.as_deref(),
                    &phase_str,
                );
                let _ = reply.send(out);
            })
        {
            tracing::error!("failed to spawn tests_run worker thread: {e}");
        }
    }

    fn spawn_build_command(&self, args: Value, reply: SyncSender<ToolOutput>) {
        let action = args
            .get("action")
            .and_then(|v| v.as_str())
            .unwrap_or("")
            .to_string();
        let phase_str = self.mcp.shared().phase().as_str().to_string();

        match action.as_str() {
            "list_targets" => {
                let err_reply = reply.clone();
                if let Err(e) = std::thread::Builder::new()
                    .name("unbound-mcp-build-targets".into())
                    .spawn(move || {
                        let host_os = unbound_build::targets::current_host_os();
                        let targets = unbound_build::targets::list_available_build_targets(host_os);
                        let _ = reply.send(ToolOutput::Json(json!({
                            "hostOs": host_os,
                            "targets": targets,
                        })));
                    })
                {
                    tracing::error!("failed to spawn build list_targets thread: {e}");
                    let _ = err_reply.send(self.error_out(
                        "build_spawn_failed",
                        &format!("Failed to start build target probe worker: {e}"),
                    ));
                }
            }
            "run" => {
                let target_raw = match args.get("target").and_then(|v| v.as_str()) {
                    Some(t) if !t.trim().is_empty() => t.trim().to_string(),
                    _ => {
                        let _ = reply.send(self.error_out(
                            "invalid_argument",
                            "build action 'run' requires string 'target'.",
                        ));
                        return;
                    }
                };
                let target_id = match unbound_build::targets::BuildTargetId::parse(&target_raw) {
                    Ok(t) => t,
                    Err(e) => {
                        let _ = reply.send(self.error_out("invalid_argument", &e.to_string()));
                        return;
                    }
                };
                let output_path = args
                    .get("outputPath")
                    .and_then(|v| v.as_str())
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                    .map(PathBuf::from);
                let development = args
                    .get("development")
                    .and_then(|v| v.as_bool())
                    .unwrap_or(false);
                let scenes: Vec<String> = match args.get("scenes") {
                    None | Some(Value::Null) => Vec::new(),
                    Some(Value::Array(arr)) => {
                        let mut out = Vec::with_capacity(arr.len());
                        for item in arr {
                            let Some(raw) = item.as_str().map(str::trim).filter(|s| !s.is_empty())
                            else {
                                let _ = reply.send(self.error_out(
                                    "invalid_argument",
                                    "Each entry in 'scenes' must be a non-empty string.",
                                ));
                                return;
                            };
                            let normalized = raw.replace('\\', "/");
                            let p = std::path::Path::new(&normalized);
                            if p.is_absolute()
                                || p.components().any(|c| {
                                    matches!(
                                        c,
                                        std::path::Component::ParentDir
                                            | std::path::Component::RootDir
                                            | std::path::Component::Prefix(_)
                                    )
                                })
                            {
                                let _ = reply.send(self.error_out(
                                    "invalid_argument",
                                    &format!("Invalid scene path '{raw}': must be project-relative without '..'."),
                                ));
                                return;
                            }
                            out.push(normalized);
                        }
                        out
                    }
                    Some(_) => {
                        let _ = reply.send(self.error_out(
                            "invalid_argument",
                            "Parameter 'scenes' must be an array of strings.",
                        ));
                        return;
                    }
                };
                let timeout_seconds = args
                    .get("timeoutSeconds")
                    .and_then(|v| v.as_u64())
                    .unwrap_or(unbound_mcp::facade::DEFAULT_BUILD_TIMEOUT_SECONDS)
                    .clamp(
                        unbound_mcp::facade::MIN_BUILD_TIMEOUT_SECONDS,
                        unbound_mcp::facade::MAX_BUILD_TIMEOUT_SECONDS,
                    );
                let mut effective_timeout = Duration::from_secs(timeout_seconds);
                if let Some(timeout_ms) = args.get("timeoutMs").and_then(|v| v.as_u64()) {
                    effective_timeout = effective_timeout.min(Duration::from_millis(timeout_ms));
                }

                let project_root = self.project_root.clone();
                let unbound_dir = self.unbound_dir.clone();
                let err_reply = reply.clone();
                if let Err(e) = std::thread::Builder::new()
                    .name("unbound-mcp-build-run".into())
                    .spawn(move || {
                        let out = run_build_subprocess(
                            &project_root,
                            &unbound_dir,
                            target_id,
                            output_path.as_deref(),
                            development,
                            &scenes,
                            effective_timeout,
                            &phase_str,
                        );
                        let _ = reply.send(out);
                    })
                {
                    tracing::error!("failed to spawn build run thread: {e}");
                    let _ = err_reply.send(self.error_out(
                        "build_spawn_failed",
                        &format!("Failed to start build worker thread: {e}"),
                    ));
                }
            }
            other => {
                let _ = reply.send(self.error_out(
                    "invalid_argument",
                    &format!(
                        "Invalid action '{other}' for tool 'build'. Allowed actions: list_targets, run"
                    ),
                ));
            }
        }
    }

    fn exec_managed_raw(&self, tool: &str, arguments: Value) -> Result<Vec<u8>> {
        let payload = serde_json::to_vec(&json!({
            "tool": tool,
            "arguments": arguments,
        }))?;
        self.game.call_managed_raw("mcp-exec", &payload)
    }

    fn exec_managed_tool(&self, tool: &str, arguments: &Value) -> ToolOutput {
        let payload = match serde_json::to_vec(&json!({
            "tool": tool,
            "arguments": arguments,
        })) {
            Ok(p) => p,
            Err(e) => return self.error_out("serialization_error", &e.to_string()),
        };

        let raw = match self.game.call_managed_raw("mcp-exec", &payload) {
            Ok(bytes) => bytes,
            Err(e) => return self.error_out("managed_bridge_error", &format!("{e:#}")),
        };

        let parsed: Value = match serde_json::from_slice(&raw) {
            Ok(v) => v,
            Err(e) => {
                return self.error_out(
                    "invalid_managed_response",
                    &format!("Managed bridge returned invalid JSON: {e}"),
                );
            }
        };

        if parsed.get("ok").and_then(|v| v.as_bool()) == Some(true) {
            if let Some(b64) = parsed.get("imageBase64").and_then(|v| v.as_str()) {
                let mime = parsed
                    .get("mimeType")
                    .and_then(|v| v.as_str())
                    .unwrap_or("image/png")
                    .to_string();
                let metadata = parsed.get("metadata").cloned().unwrap_or_else(|| json!({}));
                return ToolOutput::Image {
                    mime_type: mime,
                    data_base64: b64.to_string(),
                    metadata,
                };
            }
            return ToolOutput::Json(parsed.get("result").cloned().unwrap_or_else(|| json!({})));
        }

        let err = parsed.get("error");
        let code = err
            .and_then(|e| e.get("code"))
            .and_then(|v| v.as_str())
            .unwrap_or("error")
            .to_string();
        let message = err
            .and_then(|e| e.get("message"))
            .and_then(|v| v.as_str())
            .unwrap_or("Unknown managed error")
            .to_string();
        let stack_trace = err
            .and_then(|e| e.get("stackTrace"))
            .and_then(|v| v.as_str())
            .map(|s| s.to_string());
        let details = err.and_then(|e| e.get("details")).cloned();
        let phase = err
            .and_then(|e| e.get("phase"))
            .and_then(|v| v.as_str())
            .unwrap_or_else(|| self.mcp.shared().phase().as_str())
            .to_string();
        ToolOutput::Error {
            code,
            message,
            stack_trace,
            phase,
            details,
        }
    }

    fn handle_script_create(&mut self, args: &Value) -> ToolOutput {
        let should_compile = args
            .get("compile")
            .and_then(|v| v.as_bool())
            .unwrap_or(false);
        let reload = args.get("reload").and_then(|v| v.as_bool()).unwrap_or(true);

        let mut out = self.exec_managed_tool("script_create", args);
        if should_compile {
            if let ToolOutput::Json(Value::Object(ref mut map)) = out {
                let compile_out = self.run_compile_and_reload(reload, true);
                match compile_out {
                    ToolOutput::Json(val) => {
                        let ok = val
                            .get("errorCount")
                            .and_then(|v| v.as_u64())
                            .is_some_and(|n| n == 0);
                        map.insert("compiled".into(), Value::Bool(ok));
                        map.insert("compile".into(), val);
                    }
                    ToolOutput::Error {
                        code,
                        message,
                        details,
                        ..
                    } => {
                        map.insert("compiled".into(), Value::Bool(false));
                        map.insert(
                            "compile".into(),
                            json!({
                                "error": {
                                    "code": code,
                                    "message": message,
                                    "details": details,
                                }
                            }),
                        );
                    }
                    ToolOutput::Image { .. } => {}
                }
            }
        }
        out
    }

    fn handle_asset_references_find(&self, args: &Value) -> ToolOutput {
        let phase = self.mcp.shared().phase().as_str().to_string();
        let make_err = |code: &str, msg: String| ToolOutput::Error {
            code: code.into(),
            message: msg,
            stack_trace: None,
            phase: phase.clone(),
            details: None,
        };

        let mut target_path = match args.get("path") {
            None | Some(Value::Null) => None,
            Some(Value::String(s)) => {
                let norm = s.replace('\\', "/").trim_end_matches('/').to_string();
                if norm.is_empty() { None } else { Some(norm) }
            }
            Some(_) => {
                return make_err(
                    "invalid_argument",
                    "Parameter 'path' must be a string.".into(),
                );
            }
        };
        let mut target_guid = match args.get("guid") {
            None | Some(Value::Null) => None,
            Some(Value::String(s)) => {
                let trimmed = s.trim().to_ascii_lowercase();
                if trimmed.is_empty() {
                    None
                } else {
                    Some(trimmed)
                }
            }
            Some(_) => {
                return make_err(
                    "invalid_argument",
                    "Parameter 'guid' must be a string.".into(),
                );
            }
        };

        if let Some(ref g) = target_guid {
            if !is_hex32(g) {
                return make_err(
                    "invalid_argument",
                    format!("guid must be a 32-character hex string, got '{g}'."),
                );
            }
        }

        if let Some(ref p) = target_path {
            if p.is_empty()
                || p.contains("..")
                || p.starts_with('/')
                || (!p.starts_with("Assets/") && !p.starts_with("Packages/"))
            {
                return make_err(
                    "invalid_argument",
                    format!("Asset path '{p}' must be a relative path under Assets/ or Packages/."),
                );
            }
            let from_meta = read_meta_guid(&self.project_root.join(format!("{p}.meta")));
            if let (Some(g), Some(mg)) = (&target_guid, &from_meta) {
                if !g.eq_ignore_ascii_case(mg) {
                    return make_err(
                        "invalid_argument",
                        format!("Conflicting 'path' ('{p}', GUID '{mg}') and 'guid' ('{g}')."),
                    );
                }
            }
            if target_guid.is_none() {
                target_guid = from_meta;
            }
        } else if let Some(ref g) = target_guid {
            target_path =
                find_asset_path_by_guid(&self.project_root.join("Assets"), &self.project_root, g)
                    .or_else(|| {
                        find_asset_path_by_guid(
                            &self.project_root.join("Packages"),
                            &self.project_root,
                            g,
                        )
                    });
        } else {
            return make_err(
                "invalid_argument",
                "Provide 'path' or 'guid' to asset_references_find.".into(),
            );
        }

        let Some(target_guid) = target_guid else {
            return make_err(
                "not_found",
                format!(
                    "Could not resolve a GUID for asset '{}'.",
                    target_path.as_deref().unwrap_or("")
                ),
            );
        };

        let folder = match args.get("folder") {
            None | Some(Value::Null) => "Assets".to_string(),
            Some(Value::String(s)) => s.replace('\\', "/").trim_end_matches('/').to_string(),
            Some(_) => {
                return make_err(
                    "invalid_argument",
                    "Parameter 'folder' must be a string.".into(),
                );
            }
        };
        if (folder != "Assets" && !folder.starts_with("Assets/")) || folder.contains("..") {
            return make_err(
                "invalid_argument",
                format!(
                    "'folder' must be 'Assets' or a subfolder under 'Assets/', got '{folder}'."
                ),
            );
        }

        let include_meta = match args.get("includeMeta") {
            None | Some(Value::Null) => true,
            Some(Value::Bool(b)) => *b,
            Some(_) => {
                return make_err(
                    "invalid_argument",
                    "Parameter 'includeMeta' must be a boolean.".into(),
                );
            }
        };
        let max_results = match args.get("maxResults") {
            None | Some(Value::Null) => 500,
            Some(Value::Number(num)) => match num.as_i64() {
                Some(n) if (1..=5000).contains(&n) => n as usize,
                Some(n) => {
                    return make_err(
                        "invalid_argument",
                        format!("maxResults must be in [1, 5000], got {n}."),
                    );
                }
                None => {
                    return make_err(
                        "invalid_argument",
                        "Parameter 'maxResults' must be an integer.".into(),
                    );
                }
            },
            Some(_) => {
                return make_err(
                    "invalid_argument",
                    "Parameter 'maxResults' must be an integer.".into(),
                );
            }
        };
        let max_scan_files = match args.get("maxScanFiles") {
            None | Some(Value::Null) => 50_000,
            Some(Value::Number(num)) => match num.as_i64() {
                Some(n) if (1..=100_000).contains(&n) => n as usize,
                Some(n) => {
                    return make_err(
                        "invalid_argument",
                        format!("maxScanFiles must be in [1, 100000], got {n}."),
                    );
                }
                None => {
                    return make_err(
                        "invalid_argument",
                        "Parameter 'maxScanFiles' must be an integer.".into(),
                    );
                }
            },
            Some(_) => {
                return make_err(
                    "invalid_argument",
                    "Parameter 'maxScanFiles' must be an integer.".into(),
                );
            }
        };

        let custom_exts: Option<Vec<String>> = if let Some(ext_val) = args.get("extensions") {
            if ext_val.is_null() {
                None
            } else if let Some(arr) = ext_val.as_array() {
                let mut exts = Vec::with_capacity(arr.len());
                for item in arr {
                    let Some(s) = item.as_str().map(str::trim).filter(|s| !s.is_empty()) else {
                        return make_err(
                            "invalid_argument",
                            "Each element of 'extensions' must be a non-empty string.".into(),
                        );
                    };
                    let norm = if s.starts_with('.') {
                        s.to_ascii_lowercase()
                    } else {
                        format!(".{}", s.to_ascii_lowercase())
                    };
                    exts.push(norm);
                }
                Some(exts)
            } else {
                return make_err(
                    "type_mismatch",
                    "'extensions' must be an array of file extensions.".into(),
                );
            }
        } else {
            None
        };

        let search_root = self.project_root.join(&folder);
        let mut references = Vec::new();
        let mut scanned_files: usize = 0;
        let mut truncated = false;

        if search_root.is_dir() {
            let files = collect_sorted_files(&search_root);
            let target_guid_bytes = target_guid.as_bytes();
            for full_path in files {
                let is_meta_file = full_path
                    .extension()
                    .and_then(|e| e.to_str())
                    .is_some_and(|e| e.eq_ignore_ascii_case("meta"));
                if is_meta_file {
                    continue;
                }
                if scanned_files >= max_scan_files {
                    truncated = true;
                    break;
                }

                let ext = full_path
                    .extension()
                    .and_then(|e| e.to_str())
                    .map(|e| format!(".{}", e.to_ascii_lowercase()))
                    .unwrap_or_default();

                let check_content = match &custom_exts {
                    Some(list) => list.is_empty() || list.iter().any(|e| e == &ext),
                    None => is_default_ref_scan_ext(&ext),
                };
                let meta_path = PathBuf::from(format!("{}.meta", full_path.display()));
                let check_meta = include_meta && meta_path.is_file();
                if !check_content && !check_meta {
                    continue;
                }

                scanned_files += 1;
                let rel = full_path
                    .strip_prefix(&self.project_root)
                    .unwrap_or(&full_path)
                    .to_string_lossy()
                    .replace('\\', "/");
                if target_path
                    .as_deref()
                    .is_some_and(|tp| tp.eq_ignore_ascii_case(&rel))
                {
                    continue;
                }

                let direct_matches = if check_content {
                    count_guid_refs_in_file(&full_path, target_guid_bytes, false)
                } else {
                    0
                };
                let meta_matches = if direct_matches == 0 && check_meta {
                    count_guid_refs_in_file(&meta_path, target_guid_bytes, true)
                } else {
                    0
                };
                let total_matches = direct_matches + meta_matches;
                if total_matches == 0 {
                    continue;
                }

                if references.len() >= max_results {
                    truncated = true;
                    break;
                }

                let ref_guid = read_meta_guid(&meta_path).unwrap_or_default();
                references.push(json!({
                    "path": rel,
                    "guid": ref_guid,
                    "extension": ext,
                    "type": guess_asset_type_from_ext(&ext),
                    "matchCount": total_matches,
                    "viaMeta": direct_matches == 0 && meta_matches > 0,
                }));
            }
        }

        ToolOutput::Json(json!({
            "targetPath": target_path,
            "targetGuid": target_guid,
            "folder": folder,
            "count": references.len(),
            "scannedFiles": scanned_files,
            "truncated": truncated,
            "references": references,
        }))
    }

    /// Zero-alloc per-frame check of the Play/Pause/EnteringPlay atomic bitmask reported by
    /// managed `Game.Frame`. Only updates `SharedState` and performs a full `mcp-status`
    /// snapshot refresh when a state transition actually occurred.
    fn sync_play_state_from_atomic(&mut self) {
        let current_flags = unbound_runtime::play_state_flags();
        if apply_atomic_play_state_transition(
            &mut self.last_play_state_flags,
            current_flags,
            self.should_quit,
            self.mcp.shared(),
        ) {
            self.sync_prewarm_for_phase(self.mcp.shared().phase());
            self.sync_status_from_managed();
        }
    }

    fn sync_status_from_managed(&mut self) {
        let Ok(ffi) = self.game.editor_gui_ffi() else {
            return;
        };
        let Ok(status) = ffi.read_status() else {
            return;
        };
        let synced_flags = play_state_flags_from_managed_status(
            status.is_playing,
            status.is_paused,
            Some(status.phase.as_str()),
        );
        self.last_play_state_flags = synced_flags;
        let next_phase = phase_from_play_state_flags(synced_flags, self.should_quit);

        self.set_phase(next_phase);
        self.mcp.shared().update_snapshot(|snap| {
            snap.phase = next_phase;
            snap.mode = next_phase.as_str().to_string();
            snap.is_playing = status.is_playing;
            snap.is_paused = status.is_paused;
            snap.session_generation = status.session_generation;
            snap.open_scenes = status.open_scenes;
            snap.undo = status.undo;
            snap.editor_camera = status.editor_camera;
            snap.selected_ids = status.selected_ids;
            snap.active_selection_id = status.active_selection_id;
            snap.editor_tool = status.editor_tool;
            snap.pivot_space = status.pivot_space;
            snap.prefab_stage_asset_path = status.prefab_stage_asset_path;
            snap.prefab_stage_read_only = status.prefab_stage_read_only;
            snap.prefab_stage_dirty = status.prefab_stage_dirty;
            snap.prefab_stage_in_context = status.prefab_stage_in_context;
            snap.prefab_stage_context_mode = status.prefab_stage_context_mode;
            snap.prefab_stage_auto_save = status.prefab_stage_auto_save;
            snap.stage_breadcrumbs = status
                .stage_breadcrumbs
                .into_iter()
                .map(|b| unbound_mcp::StageBreadcrumb {
                    name: b.name,
                    asset_path: b.asset_path,
                    is_prefab: b.is_prefab,
                    is_read_only: b.is_read_only,
                    is_in_context: b.is_in_context,
                    is_dirty: b.is_dirty,
                })
                .collect();
        });
    }

    fn error_out(&self, code: &str, message: &str) -> ToolOutput {
        ToolOutput::Error {
            code: code.into(),
            message: message.into(),
            stack_trace: None,
            phase: self.mcp.shared().phase().as_str().into(),
            details: None,
        }
    }
}

impl unbound_app::FrameDriver for EditSession {
    fn frame(&mut self, input: &FrameInput) -> bool {
        if self.should_quit || self.mcp.shared().is_shutdown_requested() {
            return false;
        }
        if self.pending.is_none() {
            self.drain_commands();
        }
        if self.should_quit || self.mcp.shared().is_shutdown_requested() {
            return false;
        }
        self.poll_watch_and_compile();
        if !self.game.frame(input) {
            self.should_quit = true;
            return false;
        }
        self.advance_pending_after_frame();
        self.sync_play_state_from_atomic();
        if let Some(bridge) = self.gui_bridge.as_ref() {
            bridge.set_hierarchy_revision(unbound_runtime::hierarchy_revision());
            bridge.set_has_custom_windows(unbound_runtime::has_custom_editor_windows());
        }

        // Keep GUI camera orientation gizmo, Scene View picking, and Inspector Transform in sync
        // with interactive Scene View navigation & 3D gizmo drags (both Edit Mode and Play Mode
        // when the Scene View owns input) — zero overhead when idle.
        let phase = self.mcp.shared().phase();
        let scene_nav_active = phase == SessionPhase::Edit
            || (phase == SessionPhase::Play
                && (input.editor_flags & FrameInput::EDITOR_FLAG_SCENE_VIEW_INPUT) != 0);
        if self.gui_bridge.is_some() && scene_nav_active {
            let buttons = input.mouse_buttons;
            let released = self.last_edit_mouse_buttons != 0 && buttons == 0;
            let active_nav =
                buttons != 0 || input.scroll_x.abs() > 1e-4 || input.scroll_y.abs() > 1e-4;
            if released
                || (active_nav
                    && self.last_edit_interaction_sync.elapsed() >= Duration::from_millis(33))
            {
                self.last_edit_interaction_sync = Instant::now();
                self.sync_status_from_managed();
                if released && let Some(bridge) = self.gui_bridge.as_ref() {
                    bridge.bump_inspector_revision();
                }
            }
            self.last_edit_mouse_buttons = buttons;
        } else {
            self.last_edit_mouse_buttons = 0;
        }
        !self.should_quit && !self.mcp.shared().is_shutdown_requested()
    }

    fn shutdown(&mut self) {
        self.finish_shutdown();
    }

    fn is_wall_clock_paced(&self) -> bool {
        unbound_app::FrameDriver::is_wall_clock_paced(&self.game)
    }
}

#[allow(clippy::too_many_arguments)]
fn run_tests_subprocess(
    project_root: &PathBuf,
    unbound_dir: &PathBuf,
    target: &str,
    platform: &str,
    filter: Option<&str>,
    category: Option<&str>,
    assembly_names: Option<&str>,
    phase: &str,
) -> ToolOutput {
    let exe = match std::env::current_exe().context("locate unbound executable") {
        Ok(p) => p,
        Err(e) => {
            return ToolOutput::Error {
                code: "test_run_failed".into(),
                message: e.to_string(),
                stack_trace: None,
                phase: phase.into(),
                details: None,
            };
        }
    };

    let stamp = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0);
    let results_dir = unbound_dir.join("TestResults");
    let _ = std::fs::create_dir_all(&results_dir);
    let xml_path = results_dir.join(format!("mcp-{platform}-{stamp}.xml"));

    let mut cmd = Command::new(&exe);
    cmd.arg("--project-data").arg(unbound_dir);
    if let Ok(unity) = std::env::var("UNBOUND_UNITY") {
        if !unity.is_empty() {
            cmd.arg("--unity").arg(unity);
        }
    }
    cmd.arg("test")
        .arg("-p")
        .arg(project_root)
        .arg("--target")
        .arg(target)
        .arg("--platform")
        .arg(platform)
        .arg("--results")
        .arg(&xml_path);
    if let Some(f) = filter {
        if !f.is_empty() {
            cmd.arg("--filter").arg(f);
        }
    }
    if let Some(c) = category {
        if !c.is_empty() {
            cmd.arg("--category").arg(c);
        }
    }
    if let Some(a) = assembly_names {
        if !a.is_empty() {
            cmd.arg("--assembly-names").arg(a);
        }
    }

    let output = match cmd.output() {
        Ok(o) => o,
        Err(e) => {
            return ToolOutput::Error {
                code: "test_run_failed".into(),
                message: format!("Failed to launch `unbound test`: {e}"),
                stack_trace: None,
                phase: phase.into(),
                details: None,
            };
        }
    };

    let exit_code = output.status.code().unwrap_or(-1);
    let stderr_tail = String::from_utf8_lossy(&output.stderr);
    let stdout_tail = String::from_utf8_lossy(&output.stdout);

    if xml_path.exists() {
        let xml_text = std::fs::read_to_string(&xml_path);
        let _ = std::fs::remove_file(&xml_path);
        match xml_text
            .and_then(|t| parse_nunit_xml(&t).map_err(|e| std::io::Error::other(e.to_string())))
        {
            Ok(report) => {
                return ToolOutput::Json(json!({
                    "mode": platform,
                    "exitCode": exit_code,
                    "result": report.result,
                    "total": report.total,
                    "passed": report.passed,
                    "failed": report.failed,
                    "skipped": report.skipped,
                    "inconclusive": report.inconclusive,
                    "duration": report.duration,
                    "tests": report.test_cases,
                }));
            }
            Err(e) => {
                return ToolOutput::Error {
                    code: "test_parse_failed".into(),
                    message: format!("Failed to parse NUnit XML results: {e}"),
                    stack_trace: None,
                    phase: phase.into(),
                    details: Some(json!({ "exitCode": exit_code })),
                };
            }
        }
    }

    let _ = std::fs::remove_file(&xml_path);
    ToolOutput::Error {
        code: "test_run_failed".into(),
        message: format!(
            "`unbound test --platform {platform}` exited with code {exit_code} without producing NUnit XML results."
        ),
        stack_trace: None,
        phase: phase.into(),
        details: Some(json!({
            "exitCode": exit_code,
            "stdout": stdout_tail.chars().rev().take(4000).collect::<String>().chars().rev().collect::<String>(),
            "stderr": stderr_tail.chars().rev().take(4000).collect::<String>().chars().rev().collect::<String>(),
        })),
    }
}

const MAX_BUILD_LOG_LINES: usize = 400;
const MAX_BUILD_LOG_BYTES: usize = 64 * 1024;

#[allow(clippy::too_many_arguments)]
fn run_build_subprocess(
    project_root: &std::path::Path,
    unbound_dir: &std::path::Path,
    target: unbound_build::targets::BuildTargetId,
    output_path: Option<&std::path::Path>,
    development: bool,
    scenes: &[String],
    timeout: Duration,
    phase: &str,
) -> ToolOutput {
    use std::process::Stdio;

    let started = Instant::now();
    let target_name = target.as_str();

    let resolved_out = match output_path {
        Some(p) if p.is_absolute() => p.to_path_buf(),
        Some(p) => project_root.join(p),
        None => {
            let base = unbound_dir.join("Builds").join(target_name);
            if target == unbound_build::targets::BuildTargetId::Android {
                base.join("player.apk")
            } else {
                base
            }
        }
    };

    if let Err(e) = unbound_build::build_desktop::validate_output_not_inside_project_sources(
        project_root,
        &resolved_out,
    ) {
        return ToolOutput::Error {
            code: "invalid_argument".into(),
            message: e.to_string(),
            stack_trace: None,
            phase: phase.into(),
            details: None,
        };
    }

    let exe = match std::env::current_exe().context("locate unbound executable") {
        Ok(p) => p,
        Err(e) => {
            return ToolOutput::Json(json!({
                "ok": false,
                "target": target_name,
                "artifactPath": Value::Null,
                "durationMs": started.elapsed().as_millis() as u64,
                "exitCode": -1,
                "timedOut": false,
                "error": e.to_string(),
                "logs": [],
                "logsTruncated": false,
            }));
        }
    };

    // Isolate the child build's project-data directory from the live EditSession's ProjectView.
    let build_project_data = unbound_dir.join("BuildRunnerData");
    let _ = std::fs::create_dir_all(&build_project_data);

    let mut cmd = Command::new(&exe);
    cmd.arg("--project-data").arg(&build_project_data);
    if let Ok(unity) = std::env::var("UNBOUND_UNITY")
        && !unity.is_empty()
    {
        cmd.arg("--unity").arg(unity);
    }
    cmd.arg("build")
        .arg("--target")
        .arg(target_name)
        .arg("-p")
        .arg(project_root)
        .arg("-o")
        .arg(&resolved_out);
    if development {
        cmd.arg("--development");
    } else {
        cmd.arg("--release");
    }
    for scene in scenes {
        cmd.arg("--scene").arg(scene);
    }
    cmd.stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    // Place the build subprocess in its own Unix process group so a timeout cleanly terminates
    // any grandchildren (e.g. gradle, xcodebuild, iconutil) that inherited stdout/stderr pipes.
    #[cfg(unix)]
    {
        use std::os::unix::process::CommandExt;
        cmd.process_group(0);
    }

    let mut child = match cmd.spawn() {
        Ok(c) => c,
        Err(e) => {
            return ToolOutput::Json(json!({
                "ok": false,
                "target": target_name,
                "artifactPath": Value::Null,
                "durationMs": started.elapsed().as_millis() as u64,
                "exitCode": -1,
                "timedOut": false,
                "error": format!("Failed to spawn `unbound build`: {e}"),
                "logs": [],
                "logsTruncated": false,
            }));
        }
    };

    let stdout_pipe = child.stdout.take();
    let stderr_pipe = child.stderr.take();

    let stdout_handle =
        std::thread::spawn(move || drain_bounded_pipe(stdout_pipe, MAX_BUILD_LOG_LINES));
    let stderr_handle =
        std::thread::spawn(move || drain_bounded_pipe(stderr_pipe, MAX_BUILD_LOG_LINES));

    let terminate_child_tree = |child: &mut std::process::Child| {
        #[cfg(unix)]
        {
            let pid = child.id() as libc::pid_t;
            if pid > 0 {
                unsafe {
                    let _ = libc::kill(-pid, libc::SIGKILL);
                }
            }
        }
        let _ = child.kill();
        let _ = child.wait();
    };

    let mut timed_out = false;
    let status = loop {
        match child.try_wait() {
            Ok(Some(st)) => break Some(st),
            Ok(None) => {
                if started.elapsed() >= timeout {
                    timed_out = true;
                    terminate_child_tree(&mut child);
                    break None;
                }
                std::thread::sleep(Duration::from_millis(50));
            }
            Err(_) => {
                terminate_child_tree(&mut child);
                break None;
            }
        }
    };

    let (stdout_lines, stdout_truncated) = stdout_handle.join().unwrap_or_default();
    let (stderr_lines, stderr_truncated) = stderr_handle.join().unwrap_or_default();
    let duration_ms = started.elapsed().as_millis() as u64;
    let exit_code = status.and_then(|s| s.code()).unwrap_or(-1);
    let ok = !timed_out && exit_code == 0;

    let detected_artifact = stdout_lines
        .iter()
        .rev()
        .find_map(|line| line.strip_prefix("Artifact: ").map(str::trim))
        .filter(|s| !s.is_empty())
        .map(PathBuf::from)
        .or_else(|| (ok && resolved_out.exists()).then(|| resolved_out.clone()))
        .map(|p| std::fs::canonicalize(&p).unwrap_or(p));

    let mut combined_logs: Vec<String> =
        Vec::with_capacity(stdout_lines.len() + stderr_lines.len());
    combined_logs.extend(stdout_lines);
    for line in &stderr_lines {
        combined_logs.push(line.clone());
    }
    let (bounded_logs, combined_truncated) =
        bound_log_lines(combined_logs, MAX_BUILD_LOG_LINES, MAX_BUILD_LOG_BYTES);
    let logs_truncated = stdout_truncated || stderr_truncated || combined_truncated;

    let error_message = if timed_out {
        Some(format!(
            "`unbound build --target {target_name}` timed out after {:.1}s.",
            timeout.as_secs_f64()
        ))
    } else if !ok {
        stderr_lines
            .iter()
            .rev()
            .find(|l| !l.trim().is_empty())
            .cloned()
            .or_else(|| {
                bounded_logs
                    .iter()
                    .rev()
                    .find(|l| !l.trim().is_empty())
                    .cloned()
            })
            .or_else(|| {
                Some(format!(
                    "`unbound build --target {target_name}` failed with exit code {exit_code}."
                ))
            })
    } else {
        None
    };

    ToolOutput::Json(json!({
        "ok": ok,
        "target": target_name,
        "artifactPath": if ok {
            detected_artifact.map(|p| Value::String(p.display().to_string())).unwrap_or(Value::Null)
        } else {
            Value::Null
        },
        "durationMs": duration_ms,
        "exitCode": exit_code,
        "timedOut": timed_out,
        "error": error_message,
        "logs": bounded_logs,
        "logsTruncated": logs_truncated,
    }))
}

fn drain_bounded_pipe<R: std::io::Read>(pipe: Option<R>, max_lines: usize) -> (Vec<String>, bool) {
    use std::collections::VecDeque;
    use std::io::{BufRead, BufReader};

    let mut ring: VecDeque<String> = VecDeque::with_capacity(max_lines.min(64));
    let mut truncated = false;
    if let Some(pipe) = pipe {
        for line in BufReader::new(pipe).lines().map_while(Result::ok) {
            if ring.len() >= max_lines {
                ring.pop_front();
                truncated = true;
            }
            ring.push_back(line);
        }
    }
    (ring.into_iter().collect(), truncated)
}

fn bound_log_lines(lines: Vec<String>, max_lines: usize, max_bytes: usize) -> (Vec<String>, bool) {
    let mut truncated = false;
    let tail_slice = if lines.len() > max_lines {
        truncated = true;
        &lines[lines.len() - max_lines..]
    } else {
        &lines[..]
    };
    let mut out = Vec::with_capacity(tail_slice.len());
    let mut total_bytes = 0usize;
    for line in tail_slice.iter().rev() {
        let len = line.len() + 1;
        if total_bytes + len > max_bytes {
            truncated = true;
            if out.is_empty() && max_bytes > 0 {
                let mut end = max_bytes.min(line.len());
                while end > 0 && !line.is_char_boundary(end) {
                    end -= 1;
                }
                out.push(line[..end].to_string());
            }
            break;
        }
        total_bytes += len;
        out.push(line.clone());
    }
    out.reverse();
    (out, truncated)
}

/// Packs managed `mcp-status` fields into the same bitmask used by `Game.Frame`.
fn play_state_flags_from_managed_status(
    is_playing: bool,
    is_paused: bool,
    phase_name: Option<&str>,
) -> u8 {
    let mut flags = 0u8;
    if is_playing {
        flags |= unbound_runtime::FRAME_STATUS_PLAYING;
    }
    if is_paused {
        flags |= unbound_runtime::FRAME_STATUS_PAUSED;
    }
    if phase_name == Some("EnteringPlay") {
        flags |= unbound_runtime::FRAME_STATUS_ENTERING_PLAY;
    }
    flags
}

/// Maps the zero-alloc `Game.Frame` Play/Pause/EnteringPlay bitmask to a [`SessionPhase`].
fn phase_from_play_state_flags(flags: u8, should_quit: bool) -> SessionPhase {
    if should_quit {
        SessionPhase::ShuttingDown
    } else if (flags & unbound_runtime::FRAME_STATUS_ENTERING_PLAY) != 0 {
        SessionPhase::EnteringPlay
    } else if (flags & unbound_runtime::FRAME_STATUS_PLAYING) != 0 {
        if (flags & unbound_runtime::FRAME_STATUS_PAUSED) != 0 {
            SessionPhase::Paused
        } else {
            SessionPhase::Play
        }
    } else {
        SessionPhase::Edit
    }
}

/// Synchronizes the background upfront prewarm worker's pause/cancel state with [`SessionPhase`].
fn apply_prewarm_phase(prewarm: &unbound_runtime::prewarm::PrewarmProgress, phase: SessionPhase) {
    match phase {
        SessionPhase::ShuttingDown => prewarm.cancel(),
        SessionPhase::EnteringPlay
        | SessionPhase::Play
        | SessionPhase::Paused
        | SessionPhase::ExitingPlay
        | SessionPhase::Compiling
        | SessionPhase::ReloadingDomain => prewarm.set_paused(true),
        SessionPhase::Starting | SessionPhase::Edit => prewarm.set_paused(false),
    }
}

/// Applies an atomic Play/Pause/EnteringPlay transition when `current_flags` differs from
/// `last_flags`. Returns `true` only on actual state changes so steady-state frames perform
/// zero JSON-FFI calls and zero allocations.
fn apply_atomic_play_state_transition(
    last_flags: &mut u8,
    current_flags: u8,
    should_quit: bool,
    shared: &unbound_mcp::SharedState,
) -> bool {
    if current_flags == *last_flags {
        return false;
    }
    *last_flags = current_flags;
    shared.set_phase(phase_from_play_state_flags(current_flags, should_quit));
    true
}

/// Installs the global log sink forwarding every Unity `Debug.Log*` message into the
/// Rust-owned `ConsoleBuffer` inside `McpServer::shared()`.
pub fn install_console_sink(shared: Arc<unbound_mcp::SharedState>) {
    unbound_runtime::set_log_sink(Some(Arc::new(move |level, text| {
        shared.push_log(level, text);
    })));
}

fn empty_native_gui_response(req: NativeGuiRequest) -> NativeGuiResponse {
    match req {
        NativeGuiRequest::Hierarchy => NativeGuiResponse::Hierarchy {
            scenes: Vec::new(),
            elapsed: Duration::ZERO,
        },
        NativeGuiRequest::AssetList { .. } => NativeGuiResponse::AssetList { assets: Vec::new() },
        NativeGuiRequest::InspectorTransform { go_id, .. } => {
            NativeGuiResponse::InspectorTransform {
                go_id,
                transform: None,
            }
        }
        NativeGuiRequest::InspectorProps { go_id, comp_id, .. } => {
            NativeGuiResponse::InspectorProps {
                go_id,
                comp_id,
                props: Vec::new(),
                meta: ComponentPropMeta::default(),
            }
        }
        NativeGuiRequest::ComponentCatalog => NativeGuiResponse::ComponentCatalog {
            generation: 0,
            items: Vec::new(),
        },
        NativeGuiRequest::FindReferencesInScene { label, .. } => {
            NativeGuiResponse::FindReferencesInScene {
                label,
                matches: Vec::new(),
            }
        }
        NativeGuiRequest::MaterialProperties { path } => NativeGuiResponse::MaterialProperties {
            path,
            props: Vec::new(),
        },
        NativeGuiRequest::InspectorCustomGui { go_id, comp_id, .. }
        | NativeGuiRequest::InspectorCustomGuiEvents { go_id, comp_id, .. } => {
            NativeGuiResponse::InspectorCustomGui {
                go_id,
                comp_id,
                stream: GuiStreamSnapshot::default(),
            }
        }
        NativeGuiRequest::CustomWindowsList => NativeGuiResponse::CustomWindowsList {
            windows: Vec::new(),
        },
        NativeGuiRequest::CustomWindowRender { window_id, .. }
        | NativeGuiRequest::CustomWindowEvents { window_id, .. } => {
            NativeGuiResponse::CustomWindowRender {
                window_id,
                stream: GuiStreamSnapshot::default(),
            }
        }
        NativeGuiRequest::RuntimeStats => NativeGuiResponse::RuntimeStats {
            stats: RuntimeStatsData::default(),
        },
        NativeGuiRequest::TagsLayers => NativeGuiResponse::TagsLayers { data: Value::Null },
        NativeGuiRequest::RenderSettings => NativeGuiResponse::RenderSettings { data: Value::Null },
        NativeGuiRequest::PhysicsSettings => {
            NativeGuiResponse::PhysicsSettings { data: Value::Null }
        }
        NativeGuiRequest::BuildSettings => NativeGuiResponse::BuildSettings { data: Value::Null },
        NativeGuiRequest::QualitySettings => {
            NativeGuiResponse::QualitySettings { data: Value::Null }
        }
        NativeGuiRequest::PlayerSettings => NativeGuiResponse::PlayerSettings { data: Value::Null },
        NativeGuiRequest::ProjectSettings { key, .. } => NativeGuiResponse::ProjectSettingsPage {
            key,
            result: Err("Editor bridge unavailable".into()),
        },
        NativeGuiRequest::PackagesList => NativeGuiResponse::PackagesList { data: Value::Null },
        NativeGuiRequest::MenuList { .. } => NativeGuiResponse::DynamicMenus { items: Vec::new() },
        NativeGuiRequest::PrefabOverrides { go_id } => NativeGuiResponse::PrefabOverrides {
            go_id,
            overrides: PrefabOverridesData::default(),
        },
        NativeGuiRequest::AssetInfo { path } => NativeGuiResponse::AssetInfo {
            path,
            info: Value::Null,
        },
        NativeGuiRequest::AssetProperties { path } => NativeGuiResponse::AssetProperties {
            path,
            props: Vec::new(),
        },
        NativeGuiRequest::ImporterGet { path } => NativeGuiResponse::ImporterData {
            path,
            result: Err("Editor bridge unavailable".into()),
        },
        NativeGuiRequest::AssetCustomGui { path, .. }
        | NativeGuiRequest::AssetCustomGuiEvents { path, .. } => {
            NativeGuiResponse::AssetCustomGui {
                path,
                stream: GuiStreamSnapshot::default(),
            }
        }
        NativeGuiRequest::ShaderListGet => NativeGuiResponse::ShaderList {
            shaders: Vec::new(),
        },
        NativeGuiRequest::AssetPreviewUpdate { path, .. } => {
            NativeGuiResponse::AssetPreviewUpdated {
                path,
                info: NativeAssetPreviewInfo::default(),
            }
        }
        NativeGuiRequest::AudioPreviewWaveform { path, .. } => NativeGuiResponse::AudioWaveform {
            waveform: NativeAudioWaveform {
                path,
                ..Default::default()
            },
        },
        NativeGuiRequest::AudioPreviewPlayStop { .. } => NativeGuiResponse::AudioPlayback {
            playback: NativeAudioPlaybackState::default(),
        },
        NativeGuiRequest::AssetFind { query_id, .. } => NativeGuiResponse::AssetFind {
            query_id,
            results: Vec::new(),
        },
        NativeGuiRequest::AssetSubAssetsGet { path } => NativeGuiResponse::AssetSubAssets {
            path,
            sub_assets: Vec::new(),
        },
        NativeGuiRequest::AssetThumbnailRender {
            path,
            sub_asset_id,
            epoch,
            ..
        } => NativeGuiResponse::AssetThumbnailRendered {
            result: unbound_runtime::editor_gui_ffi::NativeThumbnailResult {
                path,
                sub_asset_id,
                kind: "icon".into(),
                ..Default::default()
            },
            epoch,
        },
        NativeGuiRequest::AnimationClipGet { path } => NativeGuiResponse::AnimationClip {
            path,
            data: Value::Null,
        },
        NativeGuiRequest::AnimatorControllerInspect { path } => {
            NativeGuiResponse::AnimatorController {
                path,
                data: Value::Null,
            }
        }
        NativeGuiRequest::SceneValidate => NativeGuiResponse::SceneValidate {
            report: Value::Null,
        },
        NativeGuiRequest::NavMeshState => NativeGuiResponse::NavMeshState {
            data: NavMeshStateData::default(),
        },
        NativeGuiRequest::LightingState => NativeGuiResponse::LightingState {
            data: LightingStateData::default(),
        },
        NativeGuiRequest::LightExplorerState => NativeGuiResponse::LightExplorerState {
            data: LightExplorerData::default(),
        },
        NativeGuiRequest::AudioMixerState => NativeGuiResponse::AudioMixerState {
            data: AudioMixerStateData::default(),
        },
        NativeGuiRequest::PhysicsDebugStats => NativeGuiResponse::PhysicsDebugStats {
            data: PhysicsDebugStatsData::default(),
        },
        NativeGuiRequest::OcclusionState => NativeGuiResponse::OcclusionState {
            data: OcclusionStateData::default(),
        },
    }
}

fn exec_op_value(
    ffi: &unbound_runtime::editor_gui_ffi::EditorGuiFfi,
    op: GuiOpCode,
    payload: &[u8],
) -> Value {
    match ffi.execute_op(op, payload) {
        Ok(NativeOpResponse::Ok(v)) => v,
        Ok(NativeOpResponse::Err { code, message }) => {
            tracing::warn!("native GUI op {op:?} returned error [{code}]: {message}");
            Value::Null
        }
        Err(err) => {
            tracing::warn!("native GUI op {op:?} FFI call failed: {err:#}");
            Value::Null
        }
    }
}

fn encode_project_settings_get(section: &str, asset_name: Option<&str>) -> Vec<u8> {
    let mut w = BinOpWriter::new();
    w.write_str(section).write_opt_str(asset_name);
    w.finish()
}

fn encode_native_gui_command(cmd: &NativeGuiCommand) -> (GuiOpCode, Vec<u8>) {
    match cmd {
        NativeGuiCommand::PlayEnter {
            save_prefab_before_play,
        } => {
            if *save_prefab_before_play {
                let mut w = BinOpWriter::new();
                w.write_bool(true);
                (GuiOpCode::PlayEnter, w.finish())
            } else {
                (GuiOpCode::PlayEnter, Vec::new())
            }
        }
        NativeGuiCommand::PlayStop => (GuiOpCode::PlayStop, Vec::new()),
        NativeGuiCommand::PlayPause => (GuiOpCode::PlayPause, Vec::new()),
        NativeGuiCommand::PlayResume => (GuiOpCode::PlayResume, Vec::new()),
        NativeGuiCommand::PlayStep { .. } => (GuiOpCode::PlayStep, Vec::new()),
        NativeGuiCommand::Undo { steps } => {
            let mut w = BinOpWriter::new();
            w.write_i32(*steps);
            (GuiOpCode::Undo, w.finish())
        }
        NativeGuiCommand::Redo { steps } => {
            let mut w = BinOpWriter::new();
            w.write_i32(*steps);
            (GuiOpCode::Redo, w.finish())
        }
        NativeGuiCommand::UndoBeginGroup { name } => {
            let mut w = BinOpWriter::new();
            w.write_str(name);
            (GuiOpCode::UndoBeginGroup, w.finish())
        }
        NativeGuiCommand::UndoEndGroup { collapse } => {
            let mut w = BinOpWriter::new();
            w.write_bool(*collapse);
            (GuiOpCode::UndoEndGroup, w.finish())
        }
        NativeGuiCommand::EditorSelectionSet {
            clear,
            ids,
            active_id,
        } => {
            let mut w = BinOpWriter::new();
            w.write_bool(*clear)
                .write_str_slice(ids)
                .write_opt_str(active_id.as_deref());
            (GuiOpCode::EditorSelectionSet, w.finish())
        }
        NativeGuiCommand::EditorToolSet { tool, pivot_space } => {
            let mut w = BinOpWriter::new();
            w.write_opt_str(tool.as_deref())
                .write_opt_str(pivot_space.as_deref());
            (GuiOpCode::EditorToolSet, w.finish())
        }
        NativeGuiCommand::EditorCameraSet { patch } => {
            let mut w = BinOpWriter::new();
            w.write_editor_camera_patch(patch);
            (GuiOpCode::EditorCameraSet, w.finish())
        }
        NativeGuiCommand::EditorCameraFocus { target_id } => {
            let mut w = BinOpWriter::new();
            w.write_opt_str(target_id.as_deref());
            (GuiOpCode::EditorCameraFocus, w.finish())
        }
        NativeGuiCommand::SceneDragPreview {
            asset_path,
            viewport_u,
            viewport_v,
            cancel,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(asset_path)
                .write_f32(*viewport_u)
                .write_f32(*viewport_v)
                .write_bool(*cancel);
            (GuiOpCode::SceneDragPreview, w.finish())
        }
        NativeGuiCommand::SceneDragCommit {
            asset_path,
            viewport_u,
            viewport_v,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(asset_path)
                .write_f32(*viewport_u)
                .write_f32(*viewport_v);
            (GuiOpCode::SceneDragCommit, w.finish())
        }
        NativeGuiCommand::SceneMarqueeSelect {
            u_min,
            v_min,
            u_max,
            v_max,
            mode,
        } => {
            let mut w = BinOpWriter::new();
            w.write_f32(*u_min)
                .write_f32(*v_min)
                .write_f32(*u_max)
                .write_f32(*v_max)
                .write_u8(*mode);
            (GuiOpCode::SceneMarqueeSelect, w.finish())
        }
        NativeGuiCommand::SceneNew { setup, mode } => {
            let mut w = BinOpWriter::new();
            w.write_str(setup).write_str(mode);
            (GuiOpCode::SceneNew, w.finish())
        }
        NativeGuiCommand::SceneOpen { path, mode } => {
            let mut w = BinOpWriter::new();
            w.write_str(path).write_str(mode);
            (GuiOpCode::SceneOpen, w.finish())
        }
        NativeGuiCommand::SceneClose { scene, remove } => {
            let mut w = BinOpWriter::new();
            w.write_opt_str(scene.as_deref()).write_bool(*remove);
            (GuiOpCode::SceneClose, w.finish())
        }
        NativeGuiCommand::SceneSetActive { scene } => {
            let mut w = BinOpWriter::new();
            w.write_str(scene);
            (GuiOpCode::SceneSetActive, w.finish())
        }
        NativeGuiCommand::SceneSave { scene, path } => {
            let mut w = BinOpWriter::new();
            w.write_opt_str(scene.as_deref())
                .write_opt_str(path.as_deref());
            (GuiOpCode::SceneSave, w.finish())
        }
        NativeGuiCommand::SceneSaveAll => (GuiOpCode::SceneSaveAll, Vec::new()),
        NativeGuiCommand::GameObjectCreate {
            name,
            primitive,
            parent_id,
            scene,
            position,
            local_euler,
            components,
            light_type,
            select,
            undo_group_name,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(name)
                .write_opt_str(primitive.as_deref())
                .write_opt_str(parent_id.as_deref())
                .write_opt_str(scene.as_deref())
                .write_opt_vec3(*position)
                .write_opt_vec3(*local_euler)
                .write_str_slice(components)
                .write_opt_i32(*light_type)
                .write_bool(*select)
                .write_opt_str(undo_group_name.as_deref());
            (GuiOpCode::GameObjectCreate, w.finish())
        }
        NativeGuiCommand::GameObjectDuplicate { id } => {
            let mut w = BinOpWriter::new();
            w.write_str(id);
            (GuiOpCode::GameObjectDuplicate, w.finish())
        }
        NativeGuiCommand::GameObjectDelete { id } => {
            let mut w = BinOpWriter::new();
            w.write_str(id);
            (GuiOpCode::GameObjectDelete, w.finish())
        }
        NativeGuiCommand::GameObjectModify {
            id,
            name,
            active,
            tag,
            layer,
            is_static,
            parent_id,
            world_position_stays,
            sibling_index,
            undo_group_name,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(id)
                .write_opt_str(name.as_deref())
                .write_opt_bool(*active)
                .write_opt_str(tag.as_deref())
                .write_opt_i32(*layer)
                .write_opt_bool(*is_static);
            match parent_id {
                None => {
                    w.write_u8(0);
                }
                Some(None) => {
                    w.write_u8(1);
                }
                Some(Some(pid)) => {
                    w.write_u8(2).write_str(pid);
                }
            }
            w.write_opt_bool(*world_position_stays)
                .write_opt_i32(*sibling_index)
                .write_opt_str(undo_group_name.as_deref());
            (GuiOpCode::GameObjectModify, w.finish())
        }
        NativeGuiCommand::TransformSet {
            id,
            space,
            position,
            local_position,
            euler_angles,
            local_euler_angles,
            local_scale,
            undo_group_name,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(id)
                .write_str(space)
                .write_opt_vec3(*position)
                .write_opt_vec3(*local_position)
                .write_opt_vec3(*euler_angles)
                .write_opt_vec3(*local_euler_angles)
                .write_opt_vec3(*local_scale)
                .write_opt_str(undo_group_name.as_deref());
            (GuiOpCode::TransformSet, w.finish())
        }
        NativeGuiCommand::ComponentAdd {
            game_object_id,
            type_name,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(game_object_id).write_str(type_name);
            (GuiOpCode::ComponentAdd, w.finish())
        }
        NativeGuiCommand::ComponentRemove { id } => {
            let mut w = BinOpWriter::new();
            w.write_str(id);
            (GuiOpCode::ComponentRemove, w.finish())
        }
        NativeGuiCommand::ComponentSetEnabled { id, enabled } => {
            let mut w = BinOpWriter::new();
            w.write_str(id).write_bool(*enabled);
            (GuiOpCode::ComponentSetEnabled, w.finish())
        }
        NativeGuiCommand::ComponentReorder { id, direction } => {
            let mut w = BinOpWriter::new();
            w.write_str(id).write_str(direction);
            (GuiOpCode::ComponentReorder, w.finish())
        }
        NativeGuiCommand::PropertySet {
            target_id,
            property_path,
            value,
            undo_group_name,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(target_id)
                .write_str(property_path)
                .write_value(value)
                .write_opt_str(undo_group_name.as_deref());
            (GuiOpCode::PropertySet, w.finish())
        }
        NativeGuiCommand::MultiGameObjectModify {
            ids,
            name,
            active,
            tag,
            layer,
            static_flags_set_mask,
            static_flags_clear_mask,
            apply_to_children,
            undo_group_name,
        } => {
            let mut w = BinOpWriter::new();
            let first = ids.first().map(String::as_str).unwrap_or("");
            let extra = if ids.len() > 1 { &ids[1..] } else { &[] };
            w.write_str(first)
                .write_opt_str(name.as_deref())
                .write_opt_bool(*active)
                .write_opt_str(tag.as_deref())
                .write_opt_i32(*layer)
                .write_opt_bool(None)
                .write_u8(0) // parent_mode = None
                .write_opt_bool(None)
                .write_opt_i32(None)
                .write_opt_str(undo_group_name.as_deref())
                .write_str_slice(extra)
                .write_u32(*static_flags_set_mask)
                .write_u32(*static_flags_clear_mask)
                .write_bool(*apply_to_children);
            (GuiOpCode::GameObjectModify, w.finish())
        }
        NativeGuiCommand::MultiTransformSet {
            ids,
            space,
            local_position,
            local_euler_angles,
            local_scale,
            pos_mask,
            rot_mask,
            scale_mask,
            undo_group_name,
        } => {
            let mut w = BinOpWriter::new();
            let first = ids.first().map(String::as_str).unwrap_or("");
            let extra = if ids.len() > 1 { &ids[1..] } else { &[] };
            w.write_str(first)
                .write_str(space)
                .write_opt_vec3(None)
                .write_opt_vec3(*local_position)
                .write_opt_vec3(None)
                .write_opt_vec3(*local_euler_angles)
                .write_opt_vec3(*local_scale)
                .write_opt_str(undo_group_name.as_deref())
                .write_str_slice(extra)
                .write_u8(*pos_mask)
                .write_u8(*rot_mask)
                .write_u8(*scale_mask);
            (GuiOpCode::TransformSet, w.finish())
        }
        NativeGuiCommand::MultiComponentAdd {
            game_object_ids,
            type_name,
        } => {
            let mut w = BinOpWriter::new();
            let first = game_object_ids.first().map(String::as_str).unwrap_or("");
            let extra = if game_object_ids.len() > 1 {
                &game_object_ids[1..]
            } else {
                &[]
            };
            w.write_str(first)
                .write_str(type_name)
                .write_str_slice(extra);
            (GuiOpCode::ComponentAdd, w.finish())
        }
        NativeGuiCommand::ComponentReset { comp_ids } => {
            let mut w = BinOpWriter::new();
            w.write_str_slice(comp_ids);
            (GuiOpCode::ComponentReset, w.finish())
        }
        NativeGuiCommand::ComponentPasteAsNew {
            game_object_ids,
            type_name,
            source_comp_id,
            fallback_props,
        } => {
            let mut w = BinOpWriter::new();
            let arr = Value::Array(
                fallback_props
                    .iter()
                    .map(|(p, v)| json!({ "path": p, "value": v }))
                    .collect(),
            );
            w.write_str_slice(game_object_ids)
                .write_str(type_name)
                .write_opt_str(source_comp_id.as_deref())
                .write_value(&arr);
            (GuiOpCode::ComponentPasteAsNew, w.finish())
        }
        NativeGuiCommand::MultiPropertySet {
            target_ids,
            property_path,
            value,
            undo_group_name,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str_slice(target_ids)
                .write_str(property_path)
                .write_value(value)
                .write_opt_str(undo_group_name.as_deref());
            (GuiOpCode::MultiPropertySet, w.finish())
        }
        NativeGuiCommand::ObjectIconSet {
            target_ids,
            preset_id,
            asset_path,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str_slice(target_ids)
                .write_i32(*preset_id)
                .write_opt_str(asset_path.as_deref());
            (GuiOpCode::ObjectIconSet, w.finish())
        }
        NativeGuiCommand::ColliderEditSet { comp_id } => {
            let mut w = BinOpWriter::new();
            w.write_opt_str(comp_id.as_deref());
            (GuiOpCode::ColliderEditSet, w.finish())
        }
        NativeGuiCommand::SceneVisibilitySet {
            action,
            include_descendants,
            ids,
        } => {
            let mut w = BinOpWriter::new();
            w.write_u8(*action)
                .write_bool(*include_descendants)
                .write_str_slice(ids);
            (GuiOpCode::SceneVisibilitySet, w.finish())
        }
        NativeGuiCommand::ScenePickingSet {
            action,
            include_descendants,
            ids,
        } => {
            let mut w = BinOpWriter::new();
            w.write_u8(*action)
                .write_bool(*include_descendants)
                .write_str_slice(ids);
            (GuiOpCode::ScenePickingSet, w.finish())
        }
        NativeGuiCommand::GameObjectCopyPaste {
            action,
            target_parent_id,
            target_scene,
            ids,
        } => {
            let mut w = BinOpWriter::new();
            w.write_u8(*action)
                .write_opt_str(target_parent_id.as_deref())
                .write_opt_str(target_scene.as_deref())
                .write_str_slice(ids);
            (GuiOpCode::GameObjectCopyPaste, w.finish())
        }
        NativeGuiCommand::UiCreate {
            kind,
            parent_id,
            scene,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(kind)
                .write_opt_str(parent_id.as_deref())
                .write_opt_str(scene.as_deref());
            (GuiOpCode::UiCreate, w.finish())
        }
        NativeGuiCommand::PrefabInstantiate {
            asset_path,
            parent_id,
            scene,
            position,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(asset_path)
                .write_opt_str(parent_id.as_deref())
                .write_opt_str(scene.as_deref())
                .write_opt_vec3(*position);
            (GuiOpCode::PrefabInstantiate, w.finish())
        }
        NativeGuiCommand::PrefabCreate {
            game_object_id,
            asset_path,
            connect,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(game_object_id)
                .write_str(asset_path)
                .write_bool(*connect);
            (GuiOpCode::PrefabCreate, w.finish())
        }
        NativeGuiCommand::PrefabUnpack { id, mode } => {
            let mut w = BinOpWriter::new();
            w.write_str(id).write_str(mode);
            (GuiOpCode::PrefabUnpack, w.finish())
        }
        NativeGuiCommand::PrefabOverrideApply {
            id,
            target_id,
            property_path,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(id)
                .write_opt_str(target_id.as_deref())
                .write_opt_str(property_path.as_deref());
            (GuiOpCode::PrefabOverrideApply, w.finish())
        }
        NativeGuiCommand::PrefabOverrideRevert {
            id,
            target_id,
            property_path,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(id)
                .write_opt_str(target_id.as_deref())
                .write_opt_str(property_path.as_deref());
            (GuiOpCode::PrefabOverrideRevert, w.finish())
        }
        NativeGuiCommand::PrefabEditOpen {
            asset_path,
            opened_from_instance_id,
            mode,
            save_current_before_open,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(asset_path)
                .write_opt_str(opened_from_instance_id.as_deref())
                .write_u8(*mode)
                .write_bool(*save_current_before_open);
            (GuiOpCode::PrefabEditOpen, w.finish())
        }
        NativeGuiCommand::PrefabEditSave => {
            (GuiOpCode::PrefabEditSave, BinOpWriter::new().finish())
        }
        NativeGuiCommand::PrefabEditClose { save_before_exit } => {
            let mut w = BinOpWriter::new();
            w.write_bool(*save_before_exit);
            (GuiOpCode::PrefabEditClose, w.finish())
        }
        NativeGuiCommand::StageNavigateTo {
            index,
            save_before_exit,
        } => {
            let mut w = BinOpWriter::new();
            w.write_u32(*index).write_bool(*save_before_exit);
            (GuiOpCode::StageNavigateTo, w.finish())
        }
        NativeGuiCommand::PrefabStageSetOptions {
            context_mode,
            auto_save,
        } => {
            let mut w = BinOpWriter::new();
            w.write_u8(context_mode.unwrap_or(255))
                .write_u8(auto_save.map(u8::from).unwrap_or(255));
            (GuiOpCode::PrefabStageSetOptions, w.finish())
        }
        NativeGuiCommand::AssetPropertySet {
            path,
            property_path,
            value,
            save,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(path)
                .write_str(property_path)
                .write_value(value)
                .write_bool(*save);
            (GuiOpCode::AssetPropertySet, w.finish())
        }
        NativeGuiCommand::AssetCreate {
            kind,
            path,
            shader,
            contents,
            type_name,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(kind)
                .write_str(path)
                .write_opt_str(shader.as_deref())
                .write_opt_str(contents.as_deref())
                .write_opt_str(type_name.as_deref());
            (GuiOpCode::AssetCreate, w.finish())
        }
        NativeGuiCommand::AssetCopy {
            source_path,
            dest_path,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(source_path).write_str(dest_path);
            (GuiOpCode::AssetCopy, w.finish())
        }
        NativeGuiCommand::AssetMove {
            source_path,
            dest_path,
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(source_path).write_str(dest_path);
            (GuiOpCode::AssetMove, w.finish())
        }
        NativeGuiCommand::AssetDelete { path } => {
            let mut w = BinOpWriter::new();
            w.write_str(path);
            (GuiOpCode::AssetDelete, w.finish())
        }
        NativeGuiCommand::AssetRefresh => (GuiOpCode::AssetRefresh, Vec::new()),
        NativeGuiCommand::AssetReimport { path } => {
            let mut w = BinOpWriter::new();
            w.write_str(path);
            (GuiOpCode::AssetReimport, w.finish())
        }
        NativeGuiCommand::ImporterApply { data, action } => {
            (GuiOpCode::ImporterApply, encode_ubi1(data, *action))
        }
        NativeGuiCommand::MaterialSetShader { path, shader_name } => {
            let mut w = BinOpWriter::new();
            w.write_str(path).write_str(shader_name);
            (GuiOpCode::MaterialSetShader, w.finish())
        }
        NativeGuiCommand::MenuExecute { path } => {
            let mut w = BinOpWriter::new();
            w.write_str(path);
            (GuiOpCode::MenuExecute, w.finish())
        }
        NativeGuiCommand::CustomWindowClose { instance_id, .. } => {
            let mut w = BinOpWriter::new();
            w.write_i32(*instance_id);
            (GuiOpCode::CustomWindowClose, w.finish())
        }
        NativeGuiCommand::OpenSpriteEditor { asset_path } => {
            let mut w = BinOpWriter::new();
            w.write_str(asset_path);
            (GuiOpCode::OpenSpriteEditor, w.finish())
        }
        NativeGuiCommand::ScriptsCompile { .. } => (GuiOpCode::AssetRefresh, Vec::new()),
        NativeGuiCommand::TagsLayersSet { patch } => {
            let mut w = BinOpWriter::new();
            w.write_value(patch);
            (GuiOpCode::TagsLayersSet, w.finish())
        }
        NativeGuiCommand::RenderSettingsSet { patch } => {
            let mut w = BinOpWriter::new();
            w.write_value(patch);
            (GuiOpCode::RenderSettingsSet, w.finish())
        }
        NativeGuiCommand::PhysicsSettingsSet { patch } => {
            let mut w = BinOpWriter::new();
            w.write_value(patch);
            (GuiOpCode::PhysicsSettingsSet, w.finish())
        }
        NativeGuiCommand::BuildSettingsSet { patch } => {
            let mut w = BinOpWriter::new();
            w.write_value(patch);
            (GuiOpCode::BuildSettingsSet, w.finish())
        }
        NativeGuiCommand::QualitySettingsSet { patch } => {
            let mut w = BinOpWriter::new();
            w.write_value(patch);
            (GuiOpCode::QualitySettingsSet, w.finish())
        }
        NativeGuiCommand::PlayerSettingsSet { patch } => {
            let mut w = BinOpWriter::new();
            w.write_value(patch);
            (GuiOpCode::PlayerSettingsSet, w.finish())
        }
        NativeGuiCommand::ProjectSettingsSet {
            section,
            asset_name,
            property_path,
            values,
            ..
        } => {
            let mut w = BinOpWriter::new();
            w.write_str(section)
                .write_opt_str(asset_name.as_deref())
                .write_opt_str(property_path.as_deref())
                .write_value(values);
            (GuiOpCode::ProjectSettingsSet, w.finish())
        }
        NativeGuiCommand::SetAsyncShaderCompilation { enabled } => {
            let mut w = BinOpWriter::new();
            w.write_bool(*enabled);
            (GuiOpCode::AsyncShaderCompilationSet, w.finish())
        }
        NativeGuiCommand::AnimationClipSetCurve { patch, .. } => {
            let mut w = BinOpWriter::new();
            w.write_value(patch);
            (GuiOpCode::AnimationClipSetCurve, w.finish())
        }
        NativeGuiCommand::AnimatorControllerEdit { patch, .. } => {
            let mut w = BinOpWriter::new();
            w.write_value(patch);
            (GuiOpCode::AnimatorControllerEdit, w.finish())
        }
        NativeGuiCommand::NavMeshBake {
            agent_radius,
            agent_height,
            agent_slope,
            agent_climb,
            static_only,
            collect_geometry,
        } => {
            let mut w = BinOpWriter::new();
            let geom = if *collect_geometry == 1 {
                "PhysicsColliders"
            } else {
                "RenderMeshes"
            };
            w.write_value(&json!({
                "agentRadius": agent_radius,
                "agentHeight": agent_height,
                "agentSlope": agent_slope,
                "agentClimb": agent_climb,
                "staticOnly": static_only,
                "collectGeometry": geom,
            }));
            (GuiOpCode::NavMeshBake, w.finish())
        }
        NativeGuiCommand::NavMeshClear => (GuiOpCode::NavMeshClear, Vec::new()),
        NativeGuiCommand::NavMeshSetArea { index, name, cost } => {
            let mut w = BinOpWriter::new();
            w.write_value(&json!({
                "index": index,
                "name": name,
                "cost": cost,
            }));
            (GuiOpCode::NavMeshSetArea, w.finish())
        }
        NativeGuiCommand::LightingSettingsSet {
            baked_gi,
            realtime_gi,
            lightmaps_mode,
            lightmap_max_size,
            lightmap_resolution,
            max_bounces,
            ambient_occlusion,
        } => {
            let mut map = serde_json::Map::new();
            if let Some(v) = baked_gi {
                map.insert("bakedGI".into(), json!(v));
            }
            if let Some(v) = realtime_gi {
                map.insert("realtimeGI".into(), json!(v));
            }
            if let Some(v) = lightmaps_mode {
                map.insert("lightmapsMode".into(), json!(v));
            }
            if let Some(v) = lightmap_max_size {
                map.insert("lightmapMaxSize".into(), json!(v));
            }
            if let Some(v) = lightmap_resolution {
                map.insert("lightmapResolution".into(), json!(v));
            }
            if let Some(v) = max_bounces {
                map.insert("maxBounces".into(), json!(v));
            }
            if let Some(v) = ambient_occlusion {
                map.insert("ambientOcclusion".into(), json!(v));
            }
            let mut w = BinOpWriter::new();
            w.write_value(&Value::Object(map));
            (GuiOpCode::LightingSettingsSet, w.finish())
        }
        NativeGuiCommand::LightingBake => (GuiOpCode::LightingBake, Vec::new()),
        NativeGuiCommand::LightingClear => (GuiOpCode::LightingClear, Vec::new()),
        NativeGuiCommand::AnimationPreviewSample {
            go_id,
            clip_path,
            time,
            active,
        } => {
            let mut w = BinOpWriter::new();
            w.write_value(&json!({
                "goId": go_id,
                "clipPath": clip_path,
                "time": time,
                "active": active,
            }));
            (GuiOpCode::AnimationPreviewSample, w.finish())
        }
        NativeGuiCommand::AudioMixerMasterSet { volume_db, paused } => {
            let mut map = serde_json::Map::new();
            map.insert("op".into(), json!("master"));
            if let Some(v) = volume_db {
                map.insert("volumeDb".into(), json!(v));
            }
            if let Some(v) = paused {
                map.insert("paused".into(), json!(v));
            }
            let mut w = BinOpWriter::new();
            w.write_value(&Value::Object(map));
            (GuiOpCode::AudioMixerSet, w.finish())
        }
        NativeGuiCommand::AudioMixerGroupSet {
            mixer_path,
            mixer_name,
            group_path,
            group_name,
            volume_db,
            pitch,
            muted,
            solo,
            bypass_effects,
        } => {
            let mut map = serde_json::Map::new();
            map.insert("op".into(), json!("group"));
            map.insert("mixerPath".into(), json!(mixer_path));
            map.insert("mixerName".into(), json!(mixer_name));
            map.insert("groupPath".into(), json!(group_path));
            map.insert("groupName".into(), json!(group_name));
            if let Some(v) = volume_db {
                map.insert("volumeDb".into(), json!(v));
            }
            if let Some(v) = pitch {
                map.insert("pitch".into(), json!(v));
            }
            if let Some(v) = muted {
                map.insert("muted".into(), json!(v));
            }
            if let Some(v) = solo {
                map.insert("solo".into(), json!(v));
            }
            if let Some(v) = bypass_effects {
                map.insert("bypassEffects".into(), json!(v));
            }
            let mut w = BinOpWriter::new();
            w.write_value(&Value::Object(map));
            (GuiOpCode::AudioMixerSet, w.finish())
        }
        NativeGuiCommand::AudioMixerSnapshotSet {
            mixer_path,
            mixer_name,
            snapshot,
            time,
        } => {
            let mut w = BinOpWriter::new();
            w.write_value(&json!({
                "op": "snapshot",
                "mixerPath": mixer_path,
                "mixerName": mixer_name,
                "snapshot": snapshot,
                "time": time,
            }));
            (GuiOpCode::AudioMixerSet, w.finish())
        }
        NativeGuiCommand::OcclusionBake {
            smallest_occluder,
            smallest_hole,
            backface_threshold,
        } => {
            let mut w = BinOpWriter::new();
            w.write_value(&json!({
                "smallestOccluder": smallest_occluder,
                "smallestHole": smallest_hole,
                "backfaceThreshold": backface_threshold,
            }));
            (GuiOpCode::OcclusionBake, w.finish())
        }
        NativeGuiCommand::OcclusionClear => (GuiOpCode::OcclusionClear, Vec::new()),
    }
}

fn parse_bin_color_arr(v: Option<&Value>, fallback: [f32; 4]) -> [f32; 4] {
    let Some(v) = v else {
        return fallback;
    };
    if let Some(arr) = v.as_array()
        && arr.len() >= 3
    {
        return [
            arr[0].as_f64().unwrap_or(fallback[0] as f64) as f32,
            arr[1].as_f64().unwrap_or(fallback[1] as f64) as f32,
            arr[2].as_f64().unwrap_or(fallback[2] as f64) as f32,
            arr.get(3)
                .and_then(|x| x.as_f64())
                .unwrap_or(fallback[3] as f64) as f32,
        ];
    }
    if let Some(obj) = v.as_object() {
        return [
            obj.get("r")
                .and_then(|x| x.as_f64())
                .unwrap_or(fallback[0] as f64) as f32,
            obj.get("g")
                .and_then(|x| x.as_f64())
                .unwrap_or(fallback[1] as f64) as f32,
            obj.get("b")
                .and_then(|x| x.as_f64())
                .unwrap_or(fallback[2] as f64) as f32,
            obj.get("a")
                .and_then(|x| x.as_f64())
                .unwrap_or(fallback[3] as f64) as f32,
        ];
    }
    fallback
}

fn parse_navmesh_state(v: &Value) -> NavMeshStateData {
    let mut out = NavMeshStateData::default();
    if v.is_null() {
        return out;
    }
    out.loaded = true;
    out.has_data = v.get("hasData").and_then(|x| x.as_bool()).unwrap_or(false);
    out.tile_count = v.get("tileCount").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.polygon_count = v.get("polygonCount").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.vertex_count = v.get("vertexCount").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.triangle_count = v.get("triangleCount").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.source_count = v.get("sourceCount").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.agent_radius = v.get("agentRadius").and_then(|x| x.as_f64()).unwrap_or(0.5) as f32;
    out.agent_height = v.get("agentHeight").and_then(|x| x.as_f64()).unwrap_or(2.0) as f32;
    out.agent_slope = v.get("agentSlope").and_then(|x| x.as_f64()).unwrap_or(45.0) as f32;
    out.agent_climb = v.get("agentClimb").and_then(|x| x.as_f64()).unwrap_or(0.4) as f32;
    out.show_overlay = v
        .get("showNavMesh")
        .and_then(|x| x.as_bool())
        .unwrap_or(false);
    if let Some(arr) = v.get("areas").and_then(|x| x.as_array()) {
        out.areas = arr
            .iter()
            .map(|a| NavMeshAreaEntry {
                index: a.get("index").and_then(|x| x.as_i64()).unwrap_or(0) as i32,
                name: a
                    .get("name")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .to_string(),
                cost: a.get("cost").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
                builtin: a.get("builtin").and_then(|x| x.as_bool()).unwrap_or(false),
            })
            .collect();
    }
    out
}

fn parse_lighting_state(v: &Value) -> LightingStateData {
    let mut out = LightingStateData::default();
    if v.is_null() {
        return out;
    }
    out.loaded = true;
    out.has_settings_asset = v
        .get("hasSettingsAsset")
        .and_then(|x| x.as_bool())
        .unwrap_or(false);
    out.baked_gi = v.get("bakedGI").and_then(|x| x.as_bool()).unwrap_or(true);
    out.realtime_gi = v
        .get("realtimeGI")
        .and_then(|x| x.as_bool())
        .unwrap_or(false);
    out.lightmaps_mode = v
        .get("lightmapsMode")
        .and_then(|x| x.as_str())
        .unwrap_or("CombinedDirectional")
        .to_string();
    out.lightmap_max_size = v
        .get("lightmapMaxSize")
        .and_then(|x| x.as_i64())
        .unwrap_or(1024) as i32;
    out.lightmap_resolution = v
        .get("lightmapResolution")
        .and_then(|x| x.as_f64())
        .unwrap_or(40.0) as f32;
    out.max_bounces = v.get("maxBounces").and_then(|x| x.as_i64()).unwrap_or(2) as i32;
    out.ambient_occlusion = v
        .get("ambientOcclusion")
        .and_then(|x| x.as_bool())
        .unwrap_or(false);
    out.is_baking = v.get("isBaking").and_then(|x| x.as_bool()).unwrap_or(false);
    out.lightmap_count = v.get("lightmapCount").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.light_probe_count = v
        .get("lightProbeCount")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out.last_bake_ms = v.get("lastBakeMs").and_then(|x| x.as_f64()).unwrap_or(0.0);
    if let Some(arr) = v.get("lightmaps").and_then(|x| x.as_array()) {
        out.lightmaps = arr
            .iter()
            .map(|m| BakedLightmapEntry {
                index: m.get("index").and_then(|x| x.as_u64()).unwrap_or(0) as u32,
                width: m.get("width").and_then(|x| x.as_u64()).unwrap_or(0) as u32,
                height: m.get("height").and_then(|x| x.as_u64()).unwrap_or(0) as u32,
                has_color: m.get("hasColor").and_then(|x| x.as_bool()).unwrap_or(false),
                has_dir: m.get("hasDir").and_then(|x| x.as_bool()).unwrap_or(false),
                has_shadow_mask: m
                    .get("hasShadowMask")
                    .and_then(|x| x.as_bool())
                    .unwrap_or(false),
            })
            .collect();
    }
    out
}

fn parse_light_explorer_state(v: &Value) -> LightExplorerData {
    let mut out = LightExplorerData::default();
    if v.is_null() {
        return out;
    }
    out.loaded = true;
    if let Some(arr) = v.get("lights").and_then(|x| x.as_array()) {
        out.lights = arr
            .iter()
            .map(|l| LightExplorerLightRow {
                go_id: l.get("goId").and_then(|x| x.as_str()).unwrap_or("").into(),
                comp_id: l
                    .get("compId")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                go_name: l
                    .get("goName")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                go_path: l
                    .get("goPath")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                active: l.get("active").and_then(|x| x.as_bool()).unwrap_or(true),
                enabled: l.get("enabled").and_then(|x| x.as_bool()).unwrap_or(true),
                layer: l.get("layer").and_then(|x| x.as_i64()).unwrap_or(0) as i32,
                is_static: l.get("isStatic").and_then(|x| x.as_bool()).unwrap_or(false),
                light_type: l
                    .get("lightType")
                    .and_then(|x| x.as_str())
                    .unwrap_or("Point")
                    .into(),
                light_mode: l
                    .get("lightMode")
                    .and_then(|x| x.as_str())
                    .unwrap_or("Realtime")
                    .into(),
                color: parse_bin_color_arr(l.get("color"), [1.0, 1.0, 1.0, 1.0]),
                intensity: l.get("intensity").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
                range: l.get("range").and_then(|x| x.as_f64()).unwrap_or(10.0) as f32,
                shadows: l
                    .get("shadows")
                    .and_then(|x| x.as_str())
                    .unwrap_or("None")
                    .into(),
            })
            .collect();
    }
    if let Some(arr) = v.get("reflectionProbes").and_then(|x| x.as_array()) {
        out.reflection_probes = arr
            .iter()
            .map(|p| LightExplorerProbeRow {
                go_id: p.get("goId").and_then(|x| x.as_str()).unwrap_or("").into(),
                comp_id: p
                    .get("compId")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                go_name: p
                    .get("goName")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                go_path: p
                    .get("goPath")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                active: p.get("active").and_then(|x| x.as_bool()).unwrap_or(true),
                enabled: p.get("enabled").and_then(|x| x.as_bool()).unwrap_or(true),
                mode: p
                    .get("mode")
                    .and_then(|x| x.as_str())
                    .unwrap_or("Baked")
                    .into(),
                resolution: p.get("resolution").and_then(|x| x.as_i64()).unwrap_or(128) as i32,
                intensity: p.get("intensity").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
                box_projection: p
                    .get("boxProjection")
                    .and_then(|x| x.as_bool())
                    .unwrap_or(false),
            })
            .collect();
    }
    if let Some(arr) = v.get("lightProbes").and_then(|x| x.as_array()) {
        out.light_probes = arr
            .iter()
            .map(|p| LightExplorerLightProbeRow {
                go_id: p.get("goId").and_then(|x| x.as_str()).unwrap_or("").into(),
                comp_id: p
                    .get("compId")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                go_name: p
                    .get("goName")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                go_path: p
                    .get("goPath")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                active: p.get("active").and_then(|x| x.as_bool()).unwrap_or(true),
                enabled: p.get("enabled").and_then(|x| x.as_bool()).unwrap_or(true),
                probe_count: p.get("probeCount").and_then(|x| x.as_u64()).unwrap_or(0) as u32,
            })
            .collect();
    }
    if let Some(arr) = v.get("emissives").and_then(|x| x.as_array()) {
        out.emissives = arr
            .iter()
            .map(|e| LightExplorerEmissiveRow {
                go_id: e.get("goId").and_then(|x| x.as_str()).unwrap_or("").into(),
                comp_id: e
                    .get("compId")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                go_name: e
                    .get("goName")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                go_path: e
                    .get("goPath")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                material_name: e
                    .get("materialName")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                emission_color: parse_bin_color_arr(e.get("emissionColor"), [1.0, 1.0, 1.0, 1.0]),
            })
            .collect();
    }
    out
}

fn parse_audio_mixer_state(v: &Value) -> AudioMixerStateData {
    let mut out = AudioMixerStateData::default();
    let (master_l, master_r, group_peaks) = unbound_runtime::state::read_audio_meter_peaks();
    out.master_peak_left = master_l;
    out.master_peak_right = master_r;
    if v.is_null() {
        return out;
    }
    out.loaded = true;
    out.master_volume_db = v
        .get("masterVolumeDb")
        .and_then(|x| x.as_f64())
        .unwrap_or(0.0) as f32;
    out.master_paused = v
        .get("masterPaused")
        .and_then(|x| x.as_bool())
        .unwrap_or(false);
    if let Some(arr) = v.get("mixers").and_then(|x| x.as_array()) {
        out.mixers = arr
            .iter()
            .map(|m| {
                let groups = m
                    .get("groups")
                    .and_then(|x| x.as_array())
                    .map(|ga| {
                        ga.iter()
                            .map(|g| {
                                let handle = g
                                    .get("handle")
                                    .and_then(|x| x.as_i64())
                                    .map(|h| h as u64)
                                    .unwrap_or(0);
                                let (pl, pr) = group_peaks
                                    .iter()
                                    .find(|(h, _, _)| *h == handle && handle != 0)
                                    .map(|&(_, l, r)| (l, r))
                                    .unwrap_or((0.0, 0.0));
                                LiveAudioMixerGroup {
                                    name: g
                                        .get("name")
                                        .and_then(|x| x.as_str())
                                        .unwrap_or("Group")
                                        .into(),
                                    path: g
                                        .get("path")
                                        .and_then(|x| x.as_str())
                                        .unwrap_or("")
                                        .into(),
                                    group_id: g
                                        .get("groupId")
                                        .and_then(|x| x.as_str())
                                        .unwrap_or("")
                                        .into(),
                                    handle,
                                    volume_db: g
                                        .get("volumeDb")
                                        .and_then(|x| x.as_f64())
                                        .unwrap_or(0.0)
                                        as f32,
                                    pitch: g.get("pitch").and_then(|x| x.as_f64()).unwrap_or(1.0)
                                        as f32,
                                    muted: g
                                        .get("muted")
                                        .and_then(|x| x.as_bool())
                                        .unwrap_or(false),
                                    solo: g.get("solo").and_then(|x| x.as_bool()).unwrap_or(false),
                                    bypass_effects: g
                                        .get("bypassEffects")
                                        .and_then(|x| x.as_bool())
                                        .unwrap_or(false),
                                    peak_left: pl,
                                    peak_right: pr,
                                }
                            })
                            .collect()
                    })
                    .unwrap_or_default();
                let snapshots = m
                    .get("snapshots")
                    .and_then(|x| x.as_array())
                    .map(|sa| {
                        sa.iter()
                            .map(|s| LiveAudioMixerSnapshot {
                                name: s.get("name").and_then(|x| x.as_str()).unwrap_or("").into(),
                                active: s.get("active").and_then(|x| x.as_bool()).unwrap_or(false),
                            })
                            .collect()
                    })
                    .unwrap_or_default();
                LiveAudioMixerAsset {
                    name: m
                        .get("name")
                        .and_then(|x| x.as_str())
                        .unwrap_or("AudioMixer")
                        .into(),
                    path: m.get("path").and_then(|x| x.as_str()).unwrap_or("").into(),
                    groups,
                    snapshots,
                }
            })
            .collect();
    }
    if let Some(arr) = v.get("sources").and_then(|x| x.as_array()) {
        out.sources = arr
            .iter()
            .map(|s| LiveAudioSourceRow {
                go_id: s.get("goId").and_then(|x| x.as_str()).unwrap_or("").into(),
                comp_id: s
                    .get("compId")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                go_name: s
                    .get("goName")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                go_path: s
                    .get("goPath")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                clip_name: s
                    .get("clipName")
                    .and_then(|x| x.as_str())
                    .unwrap_or("None")
                    .into(),
                enabled: s.get("enabled").and_then(|x| x.as_bool()).unwrap_or(true),
                volume: s.get("volume").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
                pitch: s.get("pitch").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
                mute: s.get("mute").and_then(|x| x.as_bool()).unwrap_or(false),
                looping: s.get("loop").and_then(|x| x.as_bool()).unwrap_or(false),
                is_playing: s
                    .get("isPlaying")
                    .and_then(|x| x.as_bool())
                    .unwrap_or(false),
                mixer_group: s
                    .get("mixerGroup")
                    .and_then(|x| x.as_str())
                    .unwrap_or("Master")
                    .into(),
            })
            .collect();
    }
    out
}

fn parse_physics_debug_stats(v: &Value) -> PhysicsDebugStatsData {
    let mut out = PhysicsDebugStatsData::default();
    if v.is_null() {
        return out;
    }
    out.loaded = true;
    out.rigidbodies_3d = v.get("rigidbodies3d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.awake_3d = v.get("awake3d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.sleeping_3d = v.get("sleeping3d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.kinematic_3d = v.get("kinematic3d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.static_colliders_3d = v
        .get("staticColliders3d")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out.dynamic_colliders_3d = v
        .get("dynamicColliders3d")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out.triggers_3d = v.get("triggers3d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.contacts_3d = v.get("contacts3d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.rigidbodies_2d = v.get("rigidbodies2d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.awake_2d = v.get("awake2d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.sleeping_2d = v.get("sleeping2d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.kinematic_2d = v.get("kinematic2d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.static_colliders_2d = v
        .get("staticColliders2d")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out.dynamic_colliders_2d = v
        .get("dynamicColliders2d")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out.triggers_2d = v.get("triggers2d").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.overlay_flags = v
        .get("physicsDebugFlags")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out
}

fn parse_occlusion_state(v: &Value) -> OcclusionStateData {
    let mut out = OcclusionStateData::default();
    if v.is_null() {
        return out;
    }
    out.loaded = true;
    out.smallest_occluder = v
        .get("smallestOccluder")
        .and_then(|x| x.as_f64())
        .unwrap_or(5.0) as f32;
    out.smallest_hole = v
        .get("smallestHole")
        .and_then(|x| x.as_f64())
        .unwrap_or(0.25) as f32;
    out.backface_threshold = v
        .get("backfaceThreshold")
        .and_then(|x| x.as_f64())
        .unwrap_or(100.0) as f32;
    out.occluder_static_count = v
        .get("occluderStaticCount")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out.occludee_static_count = v
        .get("occludeeStaticCount")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out.occlusion_area_count = v
        .get("occlusionAreaCount")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out.occlusion_portal_count = v
        .get("occlusionPortalCount")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out.baked_cell_count = v
        .get("bakedCellCount")
        .and_then(|x| x.as_u64())
        .unwrap_or(0) as u32;
    out.has_baked_data = v
        .get("hasBakedData")
        .and_then(|x| x.as_bool())
        .unwrap_or(false);
    out.data_size_kb = v.get("dataSizeKb").and_then(|x| x.as_u64()).unwrap_or(0) as u32;
    out.show_visualization = v
        .get("showVisualization")
        .and_then(|x| x.as_bool())
        .unwrap_or(false);
    if let Some(arr) = v.get("volumes").and_then(|x| x.as_array()) {
        out.volumes = arr
            .iter()
            .map(|row| {
                let sz = row.get("size");
                let size = if let Some(a) = sz.and_then(|s| s.as_array())
                    && a.len() >= 3
                {
                    [
                        a[0].as_f64().unwrap_or(1.0) as f32,
                        a[1].as_f64().unwrap_or(1.0) as f32,
                        a[2].as_f64().unwrap_or(1.0) as f32,
                    ]
                } else {
                    [1.0, 1.0, 1.0]
                };
                OcclusionVolumeRow {
                    go_id: row
                        .get("goId")
                        .and_then(|x| x.as_str())
                        .unwrap_or("")
                        .into(),
                    name: row
                        .get("name")
                        .and_then(|x| x.as_str())
                        .unwrap_or("")
                        .into(),
                    kind: row
                        .get("kind")
                        .and_then(|x| x.as_str())
                        .unwrap_or("OcclusionArea")
                        .into(),
                    open: row.get("open").and_then(|x| x.as_bool()).unwrap_or(true),
                    size,
                }
            })
            .collect();
    }
    out
}

fn convert_native_scene(s: unbound_runtime::editor_gui_ffi::NativeSceneTree) -> SceneTree {
    SceneTree {
        name: s.name,
        path: s.path,
        is_loaded: s.is_loaded,
        is_dirty: s.is_dirty,
        is_active: s.is_active,
        is_stage_isolated: s.is_stage_isolated,
        visibility_enabled: s.visibility_enabled,
        picking_enabled: s.picking_enabled,
        roots: s.roots.into_iter().map(convert_native_go).collect(),
    }
}

fn convert_native_go(n: unbound_runtime::editor_gui_ffi::NativeGameObjectNode) -> GameObjectNode {
    GameObjectNode {
        id: n.id,
        instance_id: n.instance_id,
        name: n.name,
        path: n.path,
        active_self: n.active_self,
        active_in_hierarchy: n.active_in_hierarchy,
        tag: n.tag,
        layer: n.layer,
        is_static: n.is_static,
        is_prefab_instance: n.is_prefab_instance,
        is_prefab_root: n.is_prefab_root,
        is_prefab_variant: n.is_prefab_variant,
        is_added_gameobject_override: n.is_added_gameobject_override,
        is_prefab_asset_missing: n.is_prefab_asset_missing,
        prefab_asset_path: n.prefab_asset_path,
        has_prefab_overrides: n.has_prefab_overrides,
        is_hidden_in_scene: n.is_hidden_in_scene,
        is_hidden_by_parent: n.is_hidden_by_parent,
        has_hidden_descendants: n.has_hidden_descendants,
        is_picking_disabled: n.is_picking_disabled,
        is_picking_disabled_by_parent: n.is_picking_disabled_by_parent,
        has_picking_disabled_descendants: n.has_picking_disabled_descendants,
        components: n
            .components
            .into_iter()
            .map(|c| ComponentSummary {
                id: c.id,
                type_name: c.type_name,
                short_name: c.short_name,
                enabled: c.enabled,
            })
            .collect(),
        children: n.children.into_iter().map(convert_native_go).collect(),
    }
}

fn convert_gui_events_to_native(
    events: Vec<unbound_editor_ui::imgui_stream::GuiEvent>,
) -> Vec<unbound_runtime::editor_gui_ffi::NativeGuiEvent> {
    events
        .into_iter()
        .map(|e| unbound_runtime::editor_gui_ffi::NativeGuiEvent {
            control_id: e.control_id,
            kind: e.kind,
            value: e.value,
        })
        .collect()
}

fn convert_native_gui_stream(
    s: unbound_runtime::editor_gui_ffi::NativeGuiStreamSnapshot,
) -> GuiStreamSnapshot {
    GuiStreamSnapshot {
        has_custom_editor: s.has_custom_editor,
        editor_type: s.editor_type,
        title: s.title,
        commands: s
            .commands
            .into_iter()
            .map(|c| GuiCmd {
                id: c.id,
                kind: c.kind,
                label: c.label,
                text: c.text,
                tooltip: c.tooltip,
                value: c.value,
                min: c.min,
                max: c.max,
                options: c.options,
                message_type: c.message_type,
                enabled: c.enabled,
                bold: c.bold,
                indent: c.indent,
                object_type: c.object_type,
                rect: c.rect,
                texture: c
                    .texture
                    .map(|t| unbound_editor_ui::imgui_stream::GuiTextureRef {
                        handle: t.handle,
                        width: t.width,
                        height: t.height,
                        uv: t.uv,
                        tint: t.tint,
                        channel_mask: t.channel_mask,
                        mip_level: t.mip_level,
                    }),
                color: c.color,
                stroke_color: c.stroke_color,
                thickness: c.thickness,
                points: c.points,
                corner_radii: c.corner_radii,
                font_size: c.font_size,
                text_align: c.text_align,
                italic: c.italic,
                wrap: c.wrap,
                border_widths: c.border_widths,
                border_colors: c.border_colors,
                mesh: c.mesh.map(|m| unbound_editor_ui::imgui_stream::GuiMesh {
                    positions: m.positions,
                    colors: m.colors,
                    indices: m.indices,
                }),
            })
            .collect(),
        error: s.error,
    }
}

fn is_hex32(s: &str) -> bool {
    s.len() == 32 && s.bytes().all(|b| b.is_ascii_hexdigit())
}

fn read_meta_guid(meta_path: &std::path::Path) -> Option<String> {
    let text = std::fs::read_to_string(meta_path).ok()?;
    for line in text.lines() {
        if let Some(rest) = line.strip_prefix("guid:") {
            let g = rest.trim();
            if is_hex32(g) {
                return Some(g.to_ascii_lowercase());
            }
            break;
        }
    }
    None
}

fn find_asset_path_by_guid(
    assets_root: &std::path::Path,
    project_root: &std::path::Path,
    target_guid: &str,
) -> Option<String> {
    if !assets_root.is_dir() {
        return None;
    }
    for file in collect_sorted_files(assets_root) {
        if file
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("meta"))
        {
            if let Some(g) = read_meta_guid(&file) {
                if g.eq_ignore_ascii_case(target_guid) {
                    let s = file.to_string_lossy();
                    let asset_full = s.strip_suffix(".meta").unwrap_or(&s);
                    let rel = std::path::Path::new(asset_full)
                        .strip_prefix(project_root)
                        .unwrap_or(std::path::Path::new(asset_full))
                        .to_string_lossy()
                        .replace('\\', "/");
                    return Some(rel);
                }
            }
        }
    }
    None
}

fn collect_sorted_files(root: &std::path::Path) -> Vec<PathBuf> {
    let mut out = Vec::new();
    let mut stack = vec![root.to_path_buf()];
    while let Some(dir) = stack.pop() {
        let Ok(rd) = std::fs::read_dir(&dir) else {
            continue;
        };
        let mut files = Vec::new();
        let mut subdirs = Vec::new();
        for entry in rd.flatten() {
            let p = entry.path();
            if let Ok(ft) = entry.file_type() {
                if ft.is_dir() {
                    subdirs.push(p);
                } else if ft.is_file() {
                    files.push(p);
                }
            }
        }
        files.sort();
        subdirs.sort();
        out.extend(files);
        for d in subdirs.into_iter().rev() {
            stack.push(d);
        }
    }
    out
}

fn is_default_ref_scan_ext(ext: &str) -> bool {
    matches!(
        ext,
        ".unity"
            | ".prefab"
            | ".mat"
            | ".asset"
            | ".controller"
            | ".overridecontroller"
            | ".anim"
            | ".terrainlayer"
            | ".spriteatlas"
            | ".spriteatlasv2"
            | ".physicmaterial"
            | ".physicsmaterial"
            | ".physicsmaterial2d"
            | ".rendertexture"
            | ".lighting"
            | ".playable"
            | ".mixer"
            | ".mask"
            | ".guiskin"
            | ".fontsettings"
            | ".flare"
            | ".preset"
            | ".signal"
            | ".inputactions"
    )
}

fn guess_asset_type_from_ext(ext: &str) -> &'static str {
    match ext {
        ".unity" => "SceneAsset",
        ".prefab" => "GameObject",
        ".mat" => "Material",
        ".cs" => "MonoScript",
        ".shader" => "Shader",
        ".anim" => "AnimationClip",
        ".controller" => "AnimatorController",
        ".terrainlayer" => "TerrainLayer",
        ".spriteatlas" | ".spriteatlasv2" => "SpriteAtlas",
        ".physicmaterial" | ".physicsmaterial" => "PhysicsMaterial",
        ".physicsmaterial2d" => "PhysicsMaterial2D",
        ".wav" | ".ogg" | ".mp3" | ".aiff" | ".flac" => "AudioClip",
        ".png" | ".jpg" | ".jpeg" | ".tga" | ".psd" | ".exr" => "Texture2D",
        ".fbx" | ".obj" | ".dae" => "GameObject",
        _ => "Object",
    }
}

fn count_guid_refs_in_file(
    path: &std::path::Path,
    target_guid_lower: &[u8],
    is_meta: bool,
) -> usize {
    if target_guid_lower.len() != 32 {
        return 0;
    }
    let Ok(bytes) = std::fs::read(path) else {
        return 0;
    };
    let slice = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&bytes);
    if !is_meta {
        let is_inputactions = path
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("inputactions"));
        if !is_inputactions && !slice.starts_with(b"%YAML") {
            return 0;
        }
    }
    if slice.len() < 37 {
        return 0;
    }

    // Fast single-pass ASCII scan for `guid:\s*<32-hex>` matching target_guid_lower.
    let mut count = 0usize;
    let mut i = 0usize;
    let len = slice.len();
    while i + 5 <= len {
        if (slice[i] == b'g' || slice[i] == b'G')
            && (slice[i + 1] == b'u' || slice[i + 1] == b'U')
            && (slice[i + 2] == b'i' || slice[i + 2] == b'I')
            && (slice[i + 3] == b'd' || slice[i + 3] == b'D')
            && slice[i + 4] == b':'
        {
            let at_line_start = i == 0 || slice[i - 1] == b'\n';
            let prev_is_word =
                i > 0 && (slice[i - 1].is_ascii_alphanumeric() || slice[i - 1] == b'_');
            if !prev_is_word && !(is_meta && at_line_start) {
                let mut j = i + 5;
                while j < len && (slice[j] == b' ' || slice[j] == b'\t') {
                    j += 1;
                }
                if j + 32 <= len {
                    let after_ok = j + 32 == len
                        || !(slice[j + 32].is_ascii_alphanumeric() || slice[j + 32] == b'_');
                    if after_ok
                        && slice[j..j + 32]
                            .iter()
                            .zip(target_guid_lower.iter())
                            .all(|(a, b)| a.to_ascii_lowercase() == *b)
                    {
                        count += 1;
                        i = j + 32;
                        continue;
                    }
                }
            }
        }
        i += 1;
    }
    count
}

/// Resolves the frame limit for `unbound edit`, defaulting to 5 frames when `--screenshot` is
/// provided without `--frames` (matching `unbound run`).
pub(crate) fn resolve_edit_frame_limit(
    frames: Option<u32>,
    screenshot: Option<&std::path::Path>,
) -> Option<u32> {
    match (frames, screenshot) {
        (None, Some(_)) => Some(5),
        (frames, _) => frames,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use unbound_mcp::SharedState;
    use unbound_runtime::{FRAME_STATUS_ENTERING_PLAY, FRAME_STATUS_PAUSED, FRAME_STATUS_PLAYING};

    #[test]
    fn atomic_play_state_tracks_transitions_without_steady_state_polling() {
        let shared = SharedState::new();
        shared.set_phase(SessionPhase::Edit);
        let mut last_flags = 0u8;
        let mut full_sync_count = 0usize;

        // 120 steady-state Edit frames -> 0 transitions, 0 JSON-FFI syncs
        for _ in 0..120 {
            if apply_atomic_play_state_transition(&mut last_flags, 0, false, &shared) {
                full_sync_count += 1;
            }
        }
        assert_eq!(full_sync_count, 0);
        assert_eq!(shared.phase(), SessionPhase::Edit);

        // Transition Edit -> EnteringPlay -> Play
        assert!(apply_atomic_play_state_transition(
            &mut last_flags,
            FRAME_STATUS_ENTERING_PLAY,
            false,
            &shared
        ));
        full_sync_count += 1;
        assert_eq!(shared.phase(), SessionPhase::EnteringPlay);

        assert!(apply_atomic_play_state_transition(
            &mut last_flags,
            FRAME_STATUS_PLAYING,
            false,
            &shared
        ));
        full_sync_count += 1;
        assert_eq!(shared.phase(), SessionPhase::Play);
        assert!(shared.snapshot().is_playing);
        assert!(!shared.snapshot().is_paused);

        // 180 steady-state Play frames (3 seconds at 60 Hz) -> 0 transitions, 0 JSON-FFI syncs!
        for _ in 0..180 {
            if apply_atomic_play_state_transition(
                &mut last_flags,
                FRAME_STATUS_PLAYING,
                false,
                &shared,
            ) {
                full_sync_count += 1;
            }
        }
        assert_eq!(full_sync_count, 2);

        // Script or hotkey pauses Play mode -> 1 immediate transition
        let paused_flags = FRAME_STATUS_PLAYING | FRAME_STATUS_PAUSED;
        assert!(apply_atomic_play_state_transition(
            &mut last_flags,
            paused_flags,
            false,
            &shared
        ));
        full_sync_count += 1;
        assert_eq!(shared.phase(), SessionPhase::Paused);
        assert!(shared.snapshot().is_playing);
        assert!(shared.snapshot().is_paused);

        // 60 steady-state Paused frames -> 0 syncs
        for _ in 0..60 {
            assert!(!apply_atomic_play_state_transition(
                &mut last_flags,
                paused_flags,
                false,
                &shared
            ));
        }

        // Script exits Play mode -> 1 immediate transition back to Edit
        assert!(apply_atomic_play_state_transition(
            &mut last_flags,
            0,
            false,
            &shared
        ));
        full_sync_count += 1;
        assert_eq!(shared.phase(), SessionPhase::Edit);
        assert!(!shared.snapshot().is_playing);
        assert!(!shared.snapshot().is_paused);
        assert_eq!(full_sync_count, 4);

        // Managed `EnteringPlay` status (isPlaying=false, phase="EnteringPlay") must map to
        // `SessionPhase::EnteringPlay` rather than clobbering back to `Edit`.
        let entering_flags =
            play_state_flags_from_managed_status(false, false, Some("EnteringPlay"));
        assert_eq!(entering_flags, FRAME_STATUS_ENTERING_PLAY);
        assert_eq!(
            phase_from_play_state_flags(entering_flags, false),
            SessionPhase::EnteringPlay
        );

        // Quitting forces ShuttingDown phase regardless of flags
        assert_eq!(
            phase_from_play_state_flags(FRAME_STATUS_PLAYING, true),
            SessionPhase::ShuttingDown
        );
    }

    #[test]
    fn encode_native_gui_commands_matches_binary_op_layout() {
        let (op, bytes) = encode_native_gui_command(&NativeGuiCommand::GameObjectCreate {
            name: "Sun".into(),
            primitive: None,
            parent_id: Some("go:1:10".into()),
            scene: None,
            position: Some([0.0, 3.0, 0.0]),
            local_euler: Some([50.0, -30.0, 0.0]),
            components: vec!["Light".into()],
            light_type: Some(1),
            select: true,
            undo_group_name: Some("Create Light".into()),
        });
        assert_eq!(op, GuiOpCode::GameObjectCreate);
        assert_eq!(&bytes[0..4], &0x3151_4255u32.to_le_bytes()); // "UBQ1"
        assert!(bytes.len() > 20);

        let (op_mod, mod_bytes) = encode_native_gui_command(&NativeGuiCommand::GameObjectModify {
            id: "go:1:42".into(),
            name: Some("Renamed".into()),
            active: Some(false),
            tag: None,
            layer: Some(5),
            is_static: Some(true),
            parent_id: Some(None), // clear to root => parentMode = 1
            world_position_stays: Some(true),
            sibling_index: Some(0),
            undo_group_name: None,
        });
        assert_eq!(op_mod, GuiOpCode::GameObjectModify);
        assert_eq!(&mod_bytes[0..4], &0x3151_4255u32.to_le_bytes());

        let (op_play, play_bytes) = encode_native_gui_command(&NativeGuiCommand::PlayEnter {
            save_prefab_before_play: false,
        });
        assert_eq!(op_play, GuiOpCode::PlayEnter);
        assert!(play_bytes.is_empty());

        let ps_bytes = encode_project_settings_get("asset", Some("AudioManager"));
        assert_eq!(&ps_bytes[0..4], &0x3151_4255u32.to_le_bytes());
    }

    #[test]
    fn read_status_active_selection_matches_decoded_hierarchy_and_resolves_in_editor_state() {
        use unbound_runtime::editor_gui_ffi::{decode_hierarchy, decode_status};

        fn push_str(buf: &mut Vec<u8>, s: &str) {
            buf.extend_from_slice(&(s.len() as u32).to_le_bytes());
            buf.extend_from_slice(s.as_bytes());
        }

        // Encode a binary hierarchy ("UBH1") for session generation 3 with GO -500 and Light -501.
        let mut hbuf = Vec::new();
        hbuf.extend_from_slice(&0x3148_4255u32.to_le_bytes()); // "UBH1"
        hbuf.extend_from_slice(&3u64.to_le_bytes()); // session_gen
        hbuf.extend_from_slice(&2u32.to_le_bytes()); // string table len
        push_str(&mut hbuf, "Untagged");
        push_str(&mut hbuf, "UnityEngine.Light");
        hbuf.extend_from_slice(&1u32.to_le_bytes()); // 1 scene
        push_str(&mut hbuf, "Main");
        push_str(&mut hbuf, "Assets/Main.unity");
        hbuf.push(1 | 4); // loaded | active
        hbuf.extend_from_slice(&1u32.to_le_bytes()); // 1 root
        hbuf.extend_from_slice(&(-500i32).to_le_bytes());
        push_str(&mut hbuf, "Directional Light");
        hbuf.extend_from_slice(&0u32.to_le_bytes()); // tag
        hbuf.extend_from_slice(&0i32.to_le_bytes()); // layer
        hbuf.push(1 | 2); // activeSelf | activeInHierarchy
        hbuf.extend_from_slice(&u32::MAX.to_le_bytes()); // no prefab path
        hbuf.extend_from_slice(&1u32.to_le_bytes()); // 1 component
        hbuf.extend_from_slice(&(-501i32).to_le_bytes());
        hbuf.extend_from_slice(&1u32.to_le_bytes()); // UnityEngine.Light
        hbuf.push(2); // enabled = true
        hbuf.extend_from_slice(&0u32.to_le_bytes()); // 0 children

        let decoded_scenes = decode_hierarchy(&hbuf).expect("decode hierarchy");
        let scenes: Vec<SceneTree> = decoded_scenes
            .into_iter()
            .map(convert_native_scene)
            .collect();
        assert_eq!(scenes[0].roots[0].id, "go:3:-500");
        assert_eq!(scenes[0].roots[0].components[0].id, "comp:3:-501");

        // Encode a binary ReadStatus ("UBS1") carrying MakeObjectHandle("go:3:-500") selection.
        let mut sbuf = Vec::new();
        sbuf.extend_from_slice(&0x3153_4255u32.to_le_bytes()); // "UBS1"
        push_str(&mut sbuf, "Edit");
        sbuf.push(0); // flags
        sbuf.extend_from_slice(&3u64.to_le_bytes()); // session_gen
        sbuf.push(0); // open_scenes = null
        sbuf.push(0); // undo = null
        sbuf.push(0); // editor_camera = null
        sbuf.extend_from_slice(&1u32.to_le_bytes()); // selected_ids len
        push_str(&mut sbuf, "go:3:-500");
        push_str(&mut sbuf, "go:3:-500"); // active_selection_id
        push_str(&mut sbuf, "move");
        push_str(&mut sbuf, "local");

        let status = decode_status(&sbuf).expect("decode status");
        let active_id = status
            .active_selection_id
            .as_deref()
            .expect("active selection id");
        assert_eq!(active_id, scenes[0].roots[0].id);

        let mut state =
            unbound_editor_ui::state::EditorState::new(unbound_editor_ui::ThemePreset::Noir);
        state.scenes = scenes;
        state.active_selection_id = status.active_selection_id.clone();
        state.selected_ids = status.selected_ids.clone();

        let found = state
            .find_gameobject(active_id)
            .expect("ReadStatus active_selection_id must resolve in EditorState::find_gameobject");
        assert_eq!(found.name, "Directional Light");
        assert_eq!(found.components[0].id, "comp:3:-501");
    }

    #[test]
    fn apply_prewarm_phase_pauses_during_play_and_compile_and_resumes_in_edit() {
        let progress = unbound_runtime::prewarm::PrewarmProgress::new();
        assert!(!progress.is_paused());
        assert!(!progress.is_cancelled());

        apply_prewarm_phase(&progress, SessionPhase::EnteringPlay);
        assert!(progress.is_paused());

        apply_prewarm_phase(&progress, SessionPhase::Play);
        assert!(progress.is_paused());

        apply_prewarm_phase(&progress, SessionPhase::Paused);
        assert!(progress.is_paused());

        apply_prewarm_phase(&progress, SessionPhase::ExitingPlay);
        assert!(progress.is_paused());

        apply_prewarm_phase(&progress, SessionPhase::Edit);
        assert!(!progress.is_paused());

        apply_prewarm_phase(&progress, SessionPhase::Compiling);
        assert!(progress.is_paused());

        apply_prewarm_phase(&progress, SessionPhase::Edit);
        assert!(!progress.is_paused());

        apply_prewarm_phase(&progress, SessionPhase::ShuttingDown);
        assert!(progress.is_cancelled());
    }

    #[test]
    fn resolve_edit_frame_limit_defaults_to_five_for_screenshot_and_preserves_explicit_counts() {
        let shot = std::path::Path::new("shot.png");
        assert_eq!(resolve_edit_frame_limit(None, None), None);
        assert_eq!(resolve_edit_frame_limit(None, Some(shot)), Some(5));
        assert_eq!(resolve_edit_frame_limit(Some(20), Some(shot)), Some(20));
        assert_eq!(resolve_edit_frame_limit(Some(10), None), Some(10));
        assert_eq!(resolve_edit_frame_limit(Some(0), Some(shot)), Some(0));
    }
}
