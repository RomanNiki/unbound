//! Lock-free/low-overhead main-thread bridge between `EditorApp` (GUI) and `EditSession` (CoreCLR).
//!
//! All live Editor GUI panel reads and polling (`Hierarchy`, `AssetList`, `InspectorTransform`,
//! `InspectorProps`, `InspectorCustomGui`, `CustomWindowsList`, `CustomWindowRender`,
//! `RuntimeStats`) travel over the typed `NativeGuiRequest` / `NativeGuiResponse` channel backed
//! by direct binary FFI (`Unbound.Host.EditorGuiNativeBridge`) with zero JSON serialization.

use crate::{
    imgui_stream::{GuiEvent, GuiStreamSnapshot},
    state::{AssetEntry, RuntimeStatsData, SceneTree, SerializedProp, TransformData},
};
use serde_json::Value;
use std::{
    collections::VecDeque,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicU64, Ordering},
    },
    time::Duration,
};
use unbound_mcp::{SharedState, ToolOutput};

/// Parses the Unity `instanceID` suffix out of a session object/window handle
/// (`"obj:{gen}:{id}"` or `"win:{gen}:{id}"`).
pub fn parse_instance_id_from_handle(handle: &str) -> Option<i32> {
    handle.rsplit(':').next()?.parse::<i32>().ok()
}

/// Metadata for an open custom C# `EditorWindow` returned over direct binary FFI.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CustomWindowMeta {
    pub window_id: String,
    pub instance_id: i32,
    pub type_name: String,
    pub title: String,
}

/// Typed native-FFI panel read / custom-GUI event request dispatched directly by `EditSession`
/// without JSON or `McpCommand` routing.
#[derive(Clone, Debug, PartialEq)]
pub enum NativeGuiRequest {
    Hierarchy,
    AssetList {
        limit: usize,
    },
    InspectorTransform {
        go_id: String,
        instance_id: i32,
    },
    InspectorProps {
        go_id: String,
        comp_id: String,
        instance_id: i32,
    },
    InspectorCustomGui {
        go_id: String,
        comp_id: String,
        instance_id: i32,
    },
    InspectorCustomGuiEvents {
        go_id: String,
        comp_id: String,
        instance_id: i32,
        events: Vec<GuiEvent>,
    },
    CustomWindowsList,
    CustomWindowRender {
        window_id: String,
        instance_id: i32,
    },
    CustomWindowEvents {
        window_id: String,
        instance_id: i32,
        events: Vec<GuiEvent>,
    },
    RuntimeStats,
}

/// Strongly typed native-FFI panel read response returned directly to `EditorApp` (zero JSON).
#[derive(Clone, Debug)]
pub enum NativeGuiResponse {
    Hierarchy {
        scenes: Vec<SceneTree>,
        elapsed: Duration,
    },
    AssetList {
        assets: Vec<AssetEntry>,
    },
    InspectorTransform {
        go_id: String,
        transform: Option<TransformData>,
    },
    InspectorProps {
        go_id: String,
        comp_id: String,
        props: Vec<SerializedProp>,
    },
    InspectorCustomGui {
        go_id: String,
        comp_id: String,
        stream: GuiStreamSnapshot,
    },
    CustomWindowsList {
        windows: Vec<CustomWindowMeta>,
    },
    CustomWindowRender {
        window_id: String,
        stream: GuiStreamSnapshot,
    },
    RuntimeStats {
        stats: RuntimeStatsData,
    },
}

/// Tag identifying which GUI cache/panel requested a legacy one-shot tool call.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum RequestTag {
    PrefabOverrides {
        go_id: String,
    },
    AssetInfo {
        path: String,
    },
    AssetProps {
        path: String,
    },
    TagsLayers,
    PhysicsSettings,
    BuildSettings,
    QualitySettings,
    PlayerSettings,
    SettingsPage(&'static str),
    SettingsWritten(&'static str),
    RenderSettings,
    PackagesList,
    SceneValidate,
    AnimationClip {
        path: String,
    },
    AnimatorController {
        path: String,
    },
    DynamicMenus,
    ObjectPickerSearch {
        query_id: u64,
    },
    ScenePickRaycast,
    Action {
        label: String,
        refresh_hierarchy: bool,
        refresh_inspector: bool,
        refresh_assets: bool,
    },
}

/// One queued GUI-originated tool invocation executed on the main thread by `EditSession`.
#[derive(Clone, Debug)]
pub struct GuiToolRequest {
    pub tool: String,
    pub arguments: Value,
    pub tag: RequestTag,
    pub is_mutation: bool,
    pub coalesce_key: Option<String>,
}

/// Completed tool response returned to `EditorApp` after `EditSession` executes it.
#[derive(Clone, Debug)]
pub struct GuiToolResponse {
    pub tool: String,
    pub tag: RequestTag,
    pub output: ToolOutput,
}

/// Shared channel connecting `EditorApp` and `EditSession` on the main thread.
pub struct EditorBridge {
    shared: Arc<SharedState>,
    pending_requests: Mutex<VecDeque<GuiToolRequest>>,
    pending_responses: Mutex<VecDeque<GuiToolResponse>>,
    pending_native_reads: Mutex<VecDeque<NativeGuiRequest>>,
    pending_native_responses: Mutex<VecDeque<NativeGuiResponse>>,
    mutation_revision: AtomicU64,
    inspector_revision: AtomicU64,
    asset_revision: AtomicU64,
    hierarchy_revision: AtomicU64,
    has_custom_windows: AtomicBool,
    settings_changed: AtomicBool,
    animator_changed: AtomicBool,
}

impl EditorBridge {
    pub fn new(shared: Arc<SharedState>) -> Arc<Self> {
        Arc::new(Self {
            shared,
            pending_requests: Mutex::new(VecDeque::new()),
            pending_responses: Mutex::new(VecDeque::new()),
            pending_native_reads: Mutex::new(VecDeque::new()),
            pending_native_responses: Mutex::new(VecDeque::new()),
            mutation_revision: AtomicU64::new(1),
            inspector_revision: AtomicU64::new(1),
            asset_revision: AtomicU64::new(1),
            hierarchy_revision: AtomicU64::new(1),
            has_custom_windows: AtomicBool::new(false),
            settings_changed: AtomicBool::new(false),
            animator_changed: AtomicBool::new(false),
        })
    }

    pub fn shared(&self) -> &Arc<SharedState> {
        &self.shared
    }

    /// Monotonic counter incremented whenever either the GUI OR an external MCP client mutates
    /// structural scene state (hierarchy, scenes, undo/redo, batch, settings).
    pub fn mutation_revision(&self) -> u64 {
        self.mutation_revision.load(Ordering::Acquire)
    }

    pub fn bump_mutation_revision(&self) {
        self.mutation_revision.fetch_add(1, Ordering::AcqRel);
        self.inspector_revision.fetch_add(1, Ordering::AcqRel);
    }

    /// Monotonic counter incremented for Inspector-only mutations (transforms, properties,
    /// material/light/camera/physics tweaks) so they refresh Inspector without forcing a
    /// full `scene_hierarchy` JSON dump.
    pub fn inspector_revision(&self) -> u64 {
        self.inspector_revision.load(Ordering::Acquire)
    }

    pub fn bump_inspector_revision(&self) {
        self.inspector_revision.fetch_add(1, Ordering::AcqRel);
    }

    /// Monotonic counter incremented when assets change (watcher, `asset_*` calls, refresh).
    pub fn asset_revision(&self) -> u64 {
        self.asset_revision.load(Ordering::Acquire)
    }

    pub fn bump_asset_revision(&self) {
        self.asset_revision.fetch_add(1, Ordering::AcqRel);
    }

    /// Monotonic counter incremented when the runtime scene hierarchy structurally changes
    /// (object create/destroy/reparent/reorder/rename/SetActive/component add-remove/scene load).
    pub fn hierarchy_revision(&self) -> u64 {
        self.hierarchy_revision.load(Ordering::Acquire)
    }

    pub fn set_hierarchy_revision(&self, rev: u64) {
        self.hierarchy_revision.store(rev, Ordering::Release);
    }

    pub fn bump_hierarchy_revision(&self) {
        self.hierarchy_revision.fetch_add(1, Ordering::AcqRel);
    }

    /// True when at least one custom C# `EditorWindow` is open (zero-alloc bit from `Game.Frame`).
    pub fn has_custom_windows(&self) -> bool {
        self.has_custom_windows.load(Ordering::Acquire)
    }

    pub fn set_has_custom_windows(&self, open: bool) {
        self.has_custom_windows.store(open, Ordering::Release);
    }

    /// Enqueues a direct typed/binary native panel read or event dispatch, deduplicating identical
    /// pending read-only polls while preserving every user interaction event.
    pub fn request_native(&self, req: NativeGuiRequest) {
        let mut q = self
            .pending_native_reads
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let is_event = matches!(
            req,
            NativeGuiRequest::InspectorCustomGuiEvents { .. }
                | NativeGuiRequest::CustomWindowEvents { .. }
        );
        if !is_event && q.iter().any(|existing| existing == &req) {
            return;
        }
        q.push_back(req);
    }

    /// Pops the next queued native GUI read (called by `EditSession` on the main thread).
    pub fn pop_native_read(&self) -> Option<NativeGuiRequest> {
        self.pending_native_reads
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .pop_front()
    }

    /// Pushes a completed typed native GUI read response back to `EditorApp`.
    pub fn push_native_response(&self, resp: NativeGuiResponse) {
        self.pending_native_responses
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push_back(resp);
    }

    /// Drains all completed typed native GUI read responses (called by `EditorApp`).
    pub fn drain_native_responses(&self, out: &mut Vec<NativeGuiResponse>) {
        let mut q = self
            .pending_native_responses
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        while let Some(resp) = q.pop_front() {
            out.push(resp);
        }
    }

    /// External edits do not have a GUI response tag. Coalesce invalidations until
    /// the next editor tick, including changes made by Undo and Redo.
    pub fn invalidate_editors(&self, tool: &str) {
        let batch = matches!(tool, "undo" | "redo" | "undo_redo" | "batch_execute");
        if batch
            || matches!(
                tool,
                "project_settings_set"
                    | "player_settings_set"
                    | "build_settings_set"
                    | "quality_settings_set"
                    | "tags_layers_set"
                    | "physics_settings_set"
                    | "render_settings_set"
            )
        {
            self.settings_changed.store(true, Ordering::Release);
        }
        if batch
            || matches!(
                tool,
                "animator_controller_edit" | "animator_controller_create"
            )
        {
            self.animator_changed.store(true, Ordering::Release);
        }
    }
    pub(crate) fn take_editor_changes(&self) -> (bool, bool) {
        (
            self.settings_changed.swap(false, Ordering::AcqRel),
            self.animator_changed.swap(false, Ordering::AcqRel),
        )
    }

    /// Enqueues a read-only tool request from the GUI.
    pub fn request(&self, tool: impl Into<String>, arguments: Value, tag: RequestTag) {
        let mut q = self
            .pending_requests
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        q.push_back(GuiToolRequest {
            tool: tool.into(),
            arguments,
            tag,
            is_mutation: false,
            coalesce_key: None,
        });
    }

    /// Enqueues a mutating tool request from the GUI.
    pub fn mutate(
        &self,
        tool: impl Into<String>,
        arguments: Value,
        label: impl Into<String>,
        refresh_hierarchy: bool,
        refresh_inspector: bool,
        refresh_assets: bool,
    ) {
        let mut q = self
            .pending_requests
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        q.push_back(GuiToolRequest {
            tool: tool.into(),
            arguments,
            tag: RequestTag::Action {
                label: label.into(),
                refresh_hierarchy,
                refresh_inspector,
                refresh_assets,
            },
            is_mutation: true,
            coalesce_key: None,
        });
    }

    /// Enqueues a mutating tool request, replacing any un-popped request with the same
    /// `(tool, coalesce_key)` so 60 FPS interactive drags never accumulate stale queued writes.
    #[allow(clippy::too_many_arguments)]
    pub fn coalesce_mutate(
        &self,
        tool: impl Into<String>,
        coalesce_key: impl Into<String>,
        arguments: Value,
        label: impl Into<String>,
        refresh_hierarchy: bool,
        refresh_inspector: bool,
        refresh_assets: bool,
    ) {
        let tool = tool.into();
        let key = coalesce_key.into();
        let mut q = self
            .pending_requests
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        // Scan backward only up to the nearest non-coalesced barrier (e.g. undo_begin_group,
        // undo_end_group, undo, redo, scene_save, gameobject_delete) so coalescing never crosses
        // an Undo group or ordering boundary.
        for existing in q.iter_mut().rev() {
            if existing.coalesce_key.is_none() {
                break;
            }
            if existing.tool == tool && existing.coalesce_key.as_deref() == Some(key.as_str()) {
                existing.arguments = arguments;
                if let RequestTag::Action {
                    refresh_hierarchy: rh,
                    refresh_inspector: ri,
                    refresh_assets: ra,
                    ..
                } = &mut existing.tag
                {
                    *rh |= refresh_hierarchy;
                    *ri |= refresh_inspector;
                    *ra |= refresh_assets;
                }
                return;
            }
        }
        q.push_back(GuiToolRequest {
            tool,
            arguments,
            tag: RequestTag::Action {
                label: label.into(),
                refresh_hierarchy,
                refresh_inspector,
                refresh_assets,
            },
            is_mutation: true,
            coalesce_key: Some(key),
        });
    }

    /// Enqueues a mutating tool request with a custom response tag.
    pub fn mutate_tagged(&self, tool: impl Into<String>, arguments: Value, tag: RequestTag) {
        let mut q = self
            .pending_requests
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        q.push_back(GuiToolRequest {
            tool: tool.into(),
            arguments,
            tag,
            is_mutation: true,
            coalesce_key: None,
        });
    }

    /// Pops the next queued GUI request (called by `EditSession` each frame).
    pub fn pop_request(&self) -> Option<GuiToolRequest> {
        self.pending_requests
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .pop_front()
    }

    /// Pushes a completed response back to `EditorApp` (called by `EditSession`).
    pub fn push_response(&self, resp: GuiToolResponse) {
        self.pending_responses
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push_back(resp);
    }

    /// Drains all completed responses (called by `EditorApp` once per frame).
    pub fn drain_responses(&self, out: &mut Vec<GuiToolResponse>) {
        let mut q = self
            .pending_responses
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        while let Some(resp) = q.pop_front() {
            out.push(resp);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn coalesce_mutate_replaces_pending_writes_and_preserves_refresh_flags() {
        let bridge = EditorBridge::new(Arc::new(SharedState::new()));
        for i in 0..60 {
            bridge.coalesce_mutate(
                "transform_set",
                "tf::pos::go1",
                json!({ "id": "go1", "localPosition": [i as f32, 0.0, 0.0] }),
                "Move Transform",
                false,
                i == 10,
                false,
            );
        }
        bridge.coalesce_mutate(
            "transform_set",
            "tf::rot::go1",
            json!({ "id": "go1", "localEulerAngles": [0.0, 45.0, 0.0] }),
            "Rotate Transform",
            false,
            false,
            false,
        );

        let first = bridge.pop_request().expect("coalesced pos request");
        assert_eq!(first.tool, "transform_set");
        assert_eq!(first.arguments["localPosition"], json!([59.0, 0.0, 0.0]));
        assert!(matches!(
            first.tag,
            RequestTag::Action {
                refresh_hierarchy: false,
                refresh_inspector: true,
                refresh_assets: false,
                ..
            }
        ));

        let second = bridge.pop_request().expect("separate key rot request");
        assert_eq!(
            second.arguments["localEulerAngles"],
            json!([0.0, 45.0, 0.0])
        );
        assert!(bridge.pop_request().is_none());
    }

    #[test]
    fn inspector_revision_does_not_bump_structural_mutation_revision() {
        let bridge = EditorBridge::new(Arc::new(SharedState::new()));
        let m0 = bridge.mutation_revision();
        let i0 = bridge.inspector_revision();
        bridge.bump_inspector_revision();
        assert_eq!(bridge.mutation_revision(), m0);
        assert_eq!(bridge.inspector_revision(), i0 + 1);

        bridge.bump_mutation_revision();
        assert_eq!(bridge.mutation_revision(), m0 + 1);
        assert_eq!(bridge.inspector_revision(), i0 + 2);
    }

    #[test]
    fn coalesce_mutate_does_not_cross_undo_or_non_coalesced_barriers() {
        let bridge = EditorBridge::new(Arc::new(SharedState::new()));
        // Drag 1: begin_group -> transform_set(1.0) -> end_group
        bridge.mutate(
            "undo_begin_group",
            json!({ "name": "Move 1" }),
            "Begin 1",
            false,
            false,
            false,
        );
        bridge.coalesce_mutate(
            "transform_set",
            "tf::pos::go1",
            json!({ "id": "go1", "localPosition": [1.0, 0.0, 0.0] }),
            "Move 1",
            false,
            true,
            false,
        );
        bridge.mutate(
            "undo_end_group",
            json!({ "collapse": true }),
            "End 1",
            false,
            false,
            false,
        );
        // Drag 2 on the exact same key before EditSession drains Drag 1:
        bridge.mutate(
            "undo_begin_group",
            json!({ "name": "Move 2" }),
            "Begin 2",
            false,
            false,
            false,
        );
        bridge.coalesce_mutate(
            "transform_set",
            "tf::pos::go1",
            json!({ "id": "go1", "localPosition": [2.0, 0.0, 0.0] }),
            "Move 2",
            false,
            false,
            false,
        );
        bridge.coalesce_mutate(
            "transform_set",
            "tf::pos::go1",
            json!({ "id": "go1", "localPosition": [3.0, 0.0, 0.0] }),
            "Move 2",
            false,
            true,
            false,
        );
        bridge.mutate(
            "undo_end_group",
            json!({ "collapse": true }),
            "End 2",
            false,
            false,
            false,
        );

        let mut drained = Vec::new();
        while let Some(req) = bridge.pop_request() {
            drained.push(req);
        }
        let tools: Vec<&str> = drained.iter().map(|r| r.tool.as_str()).collect();
        assert_eq!(
            tools,
            vec![
                "undo_begin_group",
                "transform_set",
                "undo_end_group",
                "undo_begin_group",
                "transform_set",
                "undo_end_group",
            ]
        );
        // Drag 1 kept [1.0, 0, 0]; Drag 2 coalesced 2.0 -> 3.0 without crossing the barrier!
        assert_eq!(
            drained[1].arguments["localPosition"],
            json!([1.0, 0.0, 0.0])
        );
        assert_eq!(
            drained[4].arguments["localPosition"],
            json!([3.0, 0.0, 0.0])
        );
    }
}
