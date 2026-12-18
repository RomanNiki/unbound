//! Typed Unity property drawers for Inspector component & asset fields, Transform cards,
//! Prefab override indicators, reorderable arrays, HDR color/curve/gradient pickers,
//! and the searchable Object Picker modal.

use crate::{
    bridge::{EditorBridge, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    state::{
        AssetEntry, EditorState, LiveDragUndoState, ObjectPickerState, ObjectPickerTab,
        PickerTarget, SerializedProp, TransformData,
    },
    theme::Theme,
    widgets::{self, DragChange, IconKind, ObjectDropHighlight},
};
use egui::{Color32, CornerRadius, Margin, RichText, Sense, Ui, pos2, vec2};
use serde_json::{Value, json};
use std::{
    collections::HashSet,
    time::{Duration, Instant},
};

const LIVE_DRAG_PREVIEW_INTERVAL: Duration = Duration::from_millis(40);

/// Flushes any pending abandoned-drag write (saving dirty assets if needed) and closes an open
/// live-drag undo group.
fn close_abandoned_drag(prev: LiveDragUndoState, bridge: &EditorBridge) {
    if let Some(mut final_cmd) = prev.pending_abandon_cmd {
        if let NativeGuiCommand::AssetPropertySet { save, .. } = &mut final_cmd {
            *save = true;
        }
        bridge.coalesce_command(prev.key, final_cmd, prev.label.clone(), prev.refresh);
    }
    if let Some((pair_key, mut pair_cmd)) = prev.pending_abandon_pair {
        if let NativeGuiCommand::AssetPropertySet { save, .. } = &mut pair_cmd {
            *save = true;
        }
        bridge.coalesce_command(pair_key, pair_cmd, prev.label, prev.refresh);
    }
    if prev.undo_group_open {
        bridge.send_command(
            NativeGuiCommand::UndoEndGroup { collapse: true },
            "End Drag Undo",
            RefreshFlags::new(false, true, false),
        );
    }
}

/// Closes an active live-drag undo group if one is open (e.g. if pointer was released outside
/// the widget that started the drag).
pub fn finish_live_drag_if_pointer_up(
    active_live_drag: &mut Option<LiveDragUndoState>,
    pointer_any_down: bool,
    bridge: &EditorBridge,
) {
    if !pointer_any_down && let Some(prev) = active_live_drag.take() {
        close_abandoned_drag(prev, bridge);
    }
}

/// Coalesces continuous drag edits into throttled live preview writes inside a single Undo group
/// and commits the final value + collapsed Undo step on pointer release. Discrete edits (keyboard
/// entry, checkbox toggles, combo picks) commit immediately as one Undo step.
#[allow(clippy::too_many_arguments)]
pub fn commit_coalesced_edit(
    active_live_drag: &mut Option<LiveDragUndoState>,
    bridge: &EditorBridge,
    drag_key: &str,
    undo_group_name: &str,
    command: NativeGuiCommand,
    change: DragChange,
    refresh: RefreshFlags,
) {
    if change.dragging {
        if !change.changed {
            return;
        }
        let now = Instant::now();
        let need_open = active_live_drag.as_ref().is_none_or(|d| d.key != drag_key);
        let is_asset_prop = matches!(command, NativeGuiCommand::AssetPropertySet { .. });
        if need_open {
            if let Some(prev) = active_live_drag.take() {
                close_abandoned_drag(prev, bridge);
            }
            bridge.send_command(
                NativeGuiCommand::UndoBeginGroup {
                    name: undo_group_name.to_string(),
                },
                "Begin Drag Undo",
                RefreshFlags::NONE,
            );
            let pending_abandon_cmd = is_asset_prop.then(|| command.clone());
            bridge.coalesce_command(drag_key, command, undo_group_name, RefreshFlags::NONE);
            *active_live_drag = Some(LiveDragUndoState {
                key: drag_key.to_string(),
                label: undo_group_name.to_string(),
                undo_group_open: true,
                last_preview_sent: now,
                pending_abandon_cmd,
                pending_abandon_pair: None,
                refresh,
            });
        } else if let Some(cur) = active_live_drag.as_mut() {
            if now.saturating_duration_since(cur.last_preview_sent) >= LIVE_DRAG_PREVIEW_INTERVAL {
                cur.pending_abandon_cmd = is_asset_prop.then(|| command.clone());
                bridge.coalesce_command(drag_key, command, undo_group_name, RefreshFlags::NONE);
                cur.last_preview_sent = now;
            } else {
                // Keep the newest throttled value so an abandoned drag never drops the final delta.
                cur.pending_abandon_cmd = Some(command);
            }
        }
        return;
    }

    if change.stopped {
        let was_active = active_live_drag.as_ref().is_some_and(|d| d.key == drag_key);
        if was_active || change.changed {
            bridge.coalesce_command(drag_key, command, undo_group_name, refresh);
        }
        if was_active
            && let Some(prev) = active_live_drag.take()
            && prev.undo_group_open
        {
            bridge.send_command(
                NativeGuiCommand::UndoEndGroup { collapse: true },
                "End Drag Undo",
                RefreshFlags::NONE,
            );
        }
        return;
    }

    if change.changed {
        if active_live_drag.as_ref().is_some_and(|d| d.key == drag_key)
            && let Some(prev) = active_live_drag.take()
            && prev.undo_group_open
        {
            bridge.send_command(
                NativeGuiCommand::UndoEndGroup { collapse: true },
                "End Drag Undo",
                RefreshFlags::NONE,
            );
        }
        bridge.send_command(command, undo_group_name, refresh);
    }
}

/// Coalesces two coupled drag writes (such as stretched `RectTransform` `m_AnchoredPosition` and
/// `m_SizeDelta`) under ONE shared Undo group so interactive inset dragging never thrashes Undo
/// groups or drops either property on release.
#[allow(clippy::too_many_arguments)]
pub(crate) fn commit_coalesced_pair(
    active_live_drag: &mut Option<LiveDragUndoState>,
    bridge: &EditorBridge,
    group_key: &str,
    undo_group_name: &str,
    key_a: &str,
    cmd_a: NativeGuiCommand,
    key_b: &str,
    cmd_b: NativeGuiCommand,
    change: DragChange,
    refresh: RefreshFlags,
) {
    if change.dragging {
        if !change.changed {
            return;
        }
        let now = Instant::now();
        let need_open = active_live_drag.as_ref().is_none_or(|d| d.key != group_key);
        if need_open {
            if let Some(prev) = active_live_drag.take() {
                close_abandoned_drag(prev, bridge);
            }
            bridge.send_command(
                NativeGuiCommand::UndoBeginGroup {
                    name: undo_group_name.to_string(),
                },
                "Begin Drag Undo",
                RefreshFlags::NONE,
            );
            bridge.coalesce_command(key_a, cmd_a, undo_group_name, RefreshFlags::NONE);
            bridge.coalesce_command(key_b, cmd_b, undo_group_name, RefreshFlags::NONE);
            *active_live_drag = Some(LiveDragUndoState {
                key: group_key.to_string(),
                label: undo_group_name.to_string(),
                undo_group_open: true,
                last_preview_sent: now,
                pending_abandon_cmd: None,
                pending_abandon_pair: None,
                refresh,
            });
        } else if let Some(cur) = active_live_drag.as_mut() {
            if now.saturating_duration_since(cur.last_preview_sent) >= LIVE_DRAG_PREVIEW_INTERVAL {
                cur.pending_abandon_cmd = None;
                cur.pending_abandon_pair = None;
                bridge.coalesce_command(key_a, cmd_a, undo_group_name, RefreshFlags::NONE);
                bridge.coalesce_command(key_b, cmd_b, undo_group_name, RefreshFlags::NONE);
                cur.last_preview_sent = now;
            } else {
                cur.pending_abandon_cmd = Some(cmd_a);
                cur.pending_abandon_pair = Some((key_b.to_string(), cmd_b));
            }
        }
        return;
    }

    if change.stopped {
        let was_active = active_live_drag
            .as_ref()
            .is_some_and(|d| d.key == group_key);
        if was_active || change.changed {
            bridge.coalesce_command(key_a, cmd_a, undo_group_name, RefreshFlags::NONE);
            bridge.coalesce_command(key_b, cmd_b, undo_group_name, refresh);
        }
        if was_active
            && let Some(prev) = active_live_drag.take()
            && prev.undo_group_open
        {
            bridge.send_command(
                NativeGuiCommand::UndoEndGroup { collapse: true },
                "End Drag Undo",
                RefreshFlags::NONE,
            );
        }
        return;
    }

    if change.changed {
        if active_live_drag
            .as_ref()
            .is_some_and(|d| d.key == group_key)
            && let Some(prev) = active_live_drag.take()
            && prev.undo_group_open
        {
            bridge.send_command(
                NativeGuiCommand::UndoEndGroup { collapse: true },
                "End Drag Undo",
                RefreshFlags::NONE,
            );
        }
        bridge.send_command(
            NativeGuiCommand::UndoBeginGroup {
                name: undo_group_name.to_string(),
            },
            "Begin Pair Undo",
            RefreshFlags::NONE,
        );
        bridge.send_command(cmd_a, undo_group_name, RefreshFlags::NONE);
        bridge.send_command(cmd_b, undo_group_name, refresh);
        bridge.send_command(
            NativeGuiCommand::UndoEndGroup { collapse: true },
            "End Pair Undo",
            RefreshFlags::NONE,
        );
    }
}

/// Transient drag-and-drop payload exposed to `ObjectField` drawers for the current frame.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum InspectorDragPayload {
    HierarchyObject {
        id: String,
        name: String,
        component_short_names: Vec<String>,
        component_full_names: Vec<String>,
    },
    ProjectAsset {
        path: String,
        asset_type: String,
        short_type: String,
    },
    ProjectSubAsset {
        object_id: String,
        path: String,
        name: String,
        asset_type: String,
        short_type: String,
    },
}

/// Ping request emitted when the user clicks an assigned `ObjectField` body.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum ObjectPingRequest {
    AssetPath { path: String, name: String },
    SceneInstance { instance_id: i64, name: String },
}

pub(crate) fn set_frame_drag_payload(ctx: &egui::Context, payload: Option<InspectorDragPayload>) {
    let key = egui::Id::NULL.with("unbound_inspector_drag_payload");
    let ping_key = egui::Id::NULL.with("unbound_inspector_ping_req");
    let consumed_key = egui::Id::NULL.with("unbound_inspector_drop_consumed");
    ctx.data_mut(|d| {
        match payload {
            Some(p) => {
                d.insert_temp(key, p);
            }
            None => d.remove::<InspectorDragPayload>(key),
        }
        d.remove::<ObjectPingRequest>(ping_key);
        d.insert_temp(consumed_key, false);
    });
}

pub(crate) fn take_frame_object_field_events(
    ctx: &egui::Context,
) -> (Option<ObjectPingRequest>, bool) {
    let ping_key = egui::Id::NULL.with("unbound_inspector_ping_req");
    let consumed_key = egui::Id::NULL.with("unbound_inspector_drop_consumed");
    ctx.data_mut(|d| {
        let ping = d.get_temp::<ObjectPingRequest>(ping_key);
        d.remove::<ObjectPingRequest>(ping_key);
        let consumed = d.get_temp::<bool>(consumed_key).unwrap_or(false);
        d.insert_temp(consumed_key, false);
        (ping, consumed)
    })
}

/// Returns whether a Hierarchy or Project drag payload can be dropped onto an `ObjectField`
/// expecting `expected_type` (e.g. `"Material"`, `"Texture2D"`, `"Transform"`, `"GameObject"`).
pub fn is_drag_compatible_with_object_field(
    payload: &InspectorDragPayload,
    expected_type: &str,
) -> bool {
    let exp = expected_type.trim().to_ascii_lowercase();
    if exp.is_empty() || exp == "object" {
        return true;
    }
    match payload {
        InspectorDragPayload::HierarchyObject {
            component_short_names,
            component_full_names,
            ..
        } => {
            if exp == "gameobject" || exp == "transform" || exp == "component" {
                return true;
            }
            component_short_names.iter().any(|s| {
                let sl = s.to_ascii_lowercase();
                sl == exp || sl.contains(&exp)
            }) || component_full_names.iter().any(|s| {
                let sl = s.to_ascii_lowercase();
                sl == exp || sl.ends_with(&format!(".{exp}"))
            }) || (exp == "monobehaviour"
                && component_short_names
                    .iter()
                    .any(|s| s != "Transform" && s != "RectTransform"))
                || (exp == "collider"
                    && component_short_names
                        .iter()
                        .any(|s| s.to_ascii_lowercase().contains("collider")))
                || (exp == "renderer"
                    && component_short_names
                        .iter()
                        .any(|s| s.to_ascii_lowercase().contains("renderer")))
        }
        InspectorDragPayload::ProjectSubAsset {
            asset_type,
            short_type,
            ..
        } => {
            let st = short_type.to_ascii_lowercase();
            let at = asset_type.to_ascii_lowercase();
            if st == exp || at == exp || at.ends_with(&format!(".{exp}")) {
                return true;
            }
            match exp.as_str() {
                "texture" | "texture2d" => st.contains("texture"),
                "sprite" => st == "sprite",
                "mesh" => st == "mesh",
                "material" => st.contains("material"),
                "animationclip" | "motion" => st.contains("animationclip"),
                "avatar" => st == "avatar",
                _ => false,
            }
        }
        InspectorDragPayload::ProjectAsset {
            path,
            asset_type,
            short_type,
        } => {
            let st = short_type.to_ascii_lowercase();
            let at = asset_type.to_ascii_lowercase();
            let lp = path.to_ascii_lowercase();
            if st == exp || at == exp || at.ends_with(&format!(".{exp}")) {
                return true;
            }
            match exp.as_str() {
                "material" => lp.ends_with(".mat") || st.contains("material"),
                "texture" | "texture2d" => {
                    lp.ends_with(".png")
                        || lp.ends_with(".jpg")
                        || lp.ends_with(".jpeg")
                        || lp.ends_with(".tga")
                        || lp.ends_with(".psd")
                        || lp.ends_with(".exr")
                        || st.contains("texture")
                }
                "sprite" => {
                    lp.ends_with(".png")
                        || lp.ends_with(".jpg")
                        || lp.ends_with(".tga")
                        || st.contains("sprite")
                        || st.contains("texture")
                }
                "mesh" => {
                    lp.ends_with(".fbx")
                        || lp.ends_with(".obj")
                        || lp.ends_with(".glb")
                        || lp.ends_with(".gltf")
                        || lp.ends_with(".mesh")
                        || st.contains("mesh")
                }
                "audioclip" => {
                    lp.ends_with(".wav")
                        || lp.ends_with(".ogg")
                        || lp.ends_with(".mp3")
                        || st.contains("audio")
                }
                "shader" => lp.ends_with(".shader") || st.contains("shader"),
                "animationclip" => lp.ends_with(".anim") || st.contains("animationclip"),
                "runtimeanimatorcontroller" | "animatorcontroller" => {
                    lp.ends_with(".controller") || st.contains("animator")
                }
                "gameobject" => lp.ends_with(".prefab") || lp.ends_with(".fbx"),
                "font" => lp.ends_with(".ttf") || lp.ends_with(".otf") || st.contains("font"),
                "monoscript" => lp.ends_with(".cs") || st.contains("monoscript"),
                "physicmaterial" | "physicsmaterial" => {
                    lp.ends_with(".physicmaterial") || lp.ends_with(".physicsmaterial")
                }
                _ => st.contains(&exp) || at.contains(&exp),
            }
        }
    }
}

/// Computes the Unity-style summary label for a `[Flags]` enum bitmask dropdown.
pub fn flags_enum_summary(mask: i64, names: &[String], values: &[i64]) -> String {
    if mask == 0 {
        if let Some(pos) = values.iter().position(|&v| v == 0)
            && let Some(n) = names.get(pos)
        {
            return n.clone();
        }
        return "Nothing".into();
    }
    if mask == -1 {
        return "Everything".into();
    }
    let all_bits: i64 = values
        .iter()
        .copied()
        .filter(|&v| v != -1)
        .fold(0i64, |acc, v| acc | v);
    if all_bits != 0 && (mask & all_bits) == all_bits {
        return "Everything".into();
    }
    if let Some(pos) = values.iter().position(|&v| v == mask)
        && let Some(n) = names.get(pos)
    {
        return n.clone();
    }
    let mut matched = Vec::new();
    for (name, &val) in names.iter().zip(values.iter()) {
        if val != 0 && val != -1 && (mask & val) == val {
            matched.push(name.as_str());
        }
    }
    match matched.len() {
        0 => format!("Mixed ({mask})"),
        1 => matched[0].to_string(),
        _ => "Mixed...".into(),
    }
}

/// Identifies whether a serialized property edit targets a scene Component/GameObject or an Asset.
#[derive(Clone, Copy, Debug)]
pub enum PropTarget<'a> {
    Component {
        go_id: &'a str,
        comp_id: &'a str,
        extra_comp_ids: &'a [String],
        comp_type: &'a str,
        is_prefab_instance: bool,
    },
    Asset {
        asset_path: &'a str,
    },
}

impl<'a> PropTarget<'a> {
    pub(crate) fn id_key(self) -> &'a str {
        match self {
            Self::Component { comp_id, .. } => comp_id,
            Self::Asset { asset_path } => asset_path,
        }
    }

    pub(crate) fn commit_drag(
        self,
        active_live_drag: &mut Option<LiveDragUndoState>,
        bridge: &EditorBridge,
        prop_path: &str,
        value: Value,
        label: &str,
        change: DragChange,
    ) {
        self.commit_coalesced(active_live_drag, bridge, prop_path, value, label, change);
    }

    pub(crate) fn commit_value(
        self,
        bridge: &EditorBridge,
        prop_path: &str,
        value: Value,
        label: &str,
    ) {
        self.commit(bridge, prop_path, value, label);
    }

    fn picker_target(self) -> PickerTarget {
        match self {
            Self::Component {
                comp_id,
                extra_comp_ids,
                ..
            } => {
                if extra_comp_ids.is_empty() {
                    PickerTarget::Component(comp_id.to_string())
                } else {
                    let mut all = Vec::with_capacity(1 + extra_comp_ids.len());
                    all.push(comp_id.to_string());
                    all.extend_from_slice(extra_comp_ids);
                    PickerTarget::MultiComponent(all)
                }
            }
            Self::Asset { asset_path } => PickerTarget::Asset(asset_path.to_string()),
        }
    }

    fn make_component_cmd(
        comp_id: &str,
        extra_comp_ids: &[String],
        prop_path: &str,
        value: Value,
    ) -> NativeGuiCommand {
        if extra_comp_ids.is_empty() {
            NativeGuiCommand::PropertySet {
                target_id: comp_id.to_string(),
                property_path: prop_path.to_string(),
                value,
                undo_group_name: None,
            }
        } else {
            let mut target_ids = Vec::with_capacity(1 + extra_comp_ids.len());
            target_ids.push(comp_id.to_string());
            target_ids.extend_from_slice(extra_comp_ids);
            NativeGuiCommand::MultiPropertySet {
                target_ids,
                property_path: prop_path.to_string(),
                value,
                undo_group_name: None,
            }
        }
    }

    fn commit_coalesced(
        self,
        active_live_drag: &mut Option<LiveDragUndoState>,
        bridge: &EditorBridge,
        prop_path: &str,
        value: Value,
        label: &str,
        change: DragChange,
    ) {
        let drag_key = format!("prop::{}::{prop_path}", self.id_key());
        match self {
            Self::Component {
                comp_id,
                extra_comp_ids,
                ..
            } => {
                commit_coalesced_edit(
                    active_live_drag,
                    bridge,
                    &drag_key,
                    label,
                    Self::make_component_cmd(comp_id, extra_comp_ids, prop_path, value),
                    change,
                    RefreshFlags::new(false, true, false),
                );
            }
            Self::Asset { asset_path } => {
                commit_coalesced_edit(
                    active_live_drag,
                    bridge,
                    &drag_key,
                    label,
                    NativeGuiCommand::AssetPropertySet {
                        path: asset_path.to_string(),
                        property_path: prop_path.to_string(),
                        value,
                        save: !change.dragging,
                    },
                    change,
                    RefreshFlags::new(false, true, true),
                );
            }
        }
    }

    fn commit(self, bridge: &EditorBridge, prop_path: &str, value: Value, label: &str) {
        match self {
            Self::Component {
                comp_id,
                extra_comp_ids,
                ..
            } => {
                bridge.send_command(
                    Self::make_component_cmd(comp_id, extra_comp_ids, prop_path, value),
                    label,
                    RefreshFlags::new(false, true, false),
                );
            }
            Self::Asset { asset_path } => {
                bridge.send_command(
                    NativeGuiCommand::AssetPropertySet {
                        path: asset_path.to_string(),
                        property_path: prop_path.to_string(),
                        value,
                        save: true,
                    },
                    label,
                    RefreshFlags::new(false, true, true),
                );
            }
        }
    }
}

/// Converts a Unity serialized property name (e.g. `m_LocalPosition`, `useGravity`)
/// into a human-readable Inspector label (`Local Position`, `Use Gravity`).
pub fn pretty_prop_label(raw: &str) -> String {
    let trimmed = raw
        .strip_prefix("m_")
        .or_else(|| raw.strip_prefix('_'))
        .unwrap_or(raw);
    if trimmed.is_empty() {
        return raw.to_string();
    }
    let mut out = String::with_capacity(trimmed.len() + 4);
    let chars: Vec<char> = trimmed.chars().collect();
    for (i, &ch) in chars.iter().enumerate() {
        if ch == '_' {
            if !out.ends_with(' ') && !out.is_empty() {
                out.push(' ');
            }
            continue;
        }
        if i == 0 {
            for upper in ch.to_uppercase() {
                out.push(upper);
            }
            continue;
        }
        let prev = chars[i - 1];
        let next = chars.get(i + 1).copied();
        let boundary = (ch.is_uppercase() && prev.is_lowercase())
            || (ch.is_uppercase() && prev.is_uppercase() && next.is_some_and(char::is_lowercase))
            || (ch.is_ascii_digit() && prev.is_alphabetic());
        if boundary && !out.ends_with(' ') {
            out.push(' ');
        }
        out.push(ch);
    }
    out
}

/// Checks if `prop_path` (or any compound sub-field such as `m_Color.r`) is in `overridden_paths`.
pub fn is_path_overridden(overridden: Option<&HashSet<String>>, prop_path: &str) -> bool {
    let Some(set) = overridden else {
        return false;
    };
    if set.contains(prop_path) {
        return true;
    }
    set.iter().any(|entry| {
        entry
            .strip_prefix(prop_path)
            .is_some_and(|rest| rest.starts_with('.'))
    })
}

/// Renders the Unity Transform component card with Position, Rotation, Scale RGB drag fields,
/// multi-object per-axis mixed-value `—` indicators, Reset / Reset Position / Reset Rotation /
/// Reset Scale menu, and Undo-backed `transform_set` / `multi_transform_set`.
#[allow(clippy::too_many_arguments)]
pub fn draw_transform_card(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    go_id: &str,
    extra_go_ids: &[String],
    transform_comp_id: Option<&str>,
    is_prefab_instance: bool,
) {
    let theme = state.theme.clone();
    let collapse_key = transform_comp_id
        .map(str::to_string)
        .unwrap_or_else(|| format!("transform::{go_id}"));
    let collapsed = state.inspector_collapsed_comps.contains(&collapse_key);

    let mut tf = state
        .inspected_transform
        .as_ref()
        .filter(|t| t.go_id == go_id)
        .cloned()
        .unwrap_or_else(|| TransformData {
            go_id: go_id.to_string(),
            local_position: [0.0; 3],
            local_euler_angles: [0.0; 3],
            local_scale: [1.0; 3],
            world_position: [0.0; 3],
            world_euler_angles: [0.0; 3],
            ..Default::default()
        });

    let overridden_paths = if is_prefab_instance && extra_go_ids.is_empty() {
        state
            .inspected_prefab_overrides
            .as_ref()
            .filter(|o| o.go_id == go_id)
            .map(|o| &o.overridden_paths)
    } else {
        None
    };

    let pos_overridden = is_path_overridden(overridden_paths, "m_LocalPosition");
    let rot_overridden = is_path_overridden(overridden_paths, "m_LocalRotation")
        || is_path_overridden(overridden_paths, "m_LocalEulerAnglesHint");
    let scale_overridden = is_path_overridden(overridden_paths, "m_LocalScale");

    let mut toggle_collapse = false;
    let mut reset_action: Option<&'static str> = None;
    let mut revert_prop: Option<&'static str> = None;
    let mut pos_change = DragChange::default();
    let mut pos_axis_mask = 0u8;
    let mut rot_change = DragChange::default();
    let mut rot_axis_mask = 0u8;
    let mut scale_change = DragChange::default();
    let mut scale_axis_mask = 0u8;

    let card_avail_w = ui.available_width().max(120.0);
    egui::Frame::NONE.fill(theme.panel).show(ui, |ui| {
        let card_inner_w = card_avail_w;
        ui.set_min_width(card_inner_w);
        ui.set_max_width(card_inner_w);
        ui.spacing_mut().item_spacing.y = 0.;
        // Card Header
        egui::Frame::NONE
            .fill(theme.elevated)
            .inner_margin(Margin::symmetric(10, 4))
            .show(ui, |ui| {
                let hdr_w = (card_inner_w - 20.0).max(100.0);
                ui.set_min_width(hdr_w);
                ui.set_max_width(hdr_w);
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 7.;
                    let chev = if collapsed {
                        IconKind::ChevronRight
                    } else {
                        IconKind::ChevronDown
                    };
                    let chev_resp =
                        widgets::icon_widget(ui, 12.0, chev, theme.text_3).interact(Sense::click());
                    widgets::icon_widget(ui, 16.0, IconKind::TransformTool, theme.sem_prefab);
                    let title_resp = ui.add(
                        egui::Label::new(crate::theme::heading("Transform").color(theme.text))
                            .sense(Sense::click()),
                    );
                    if chev_resp.clicked() || title_resp.clicked() {
                        toggle_collapse = true;
                    }

                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        let button =
                            widgets::icon_widget(ui, 16., IconKind::DotsVertical, theme.text_2)
                                .interact(Sense::click())
                                .on_hover_text("Transform settings");
                        egui::Popup::menu(&button).show(|ui| {
                            if ui.button("Reset").clicked() {
                                reset_action = Some("all");
                                ui.close();
                            }
                            ui.separator();
                            if ui.button("Reset Position").clicked() {
                                reset_action = Some("pos");
                                ui.close();
                            }
                            if ui.button("Reset Rotation").clicked() {
                                reset_action = Some("rot");
                                ui.close();
                            }
                            if ui.button("Reset Scale").clicked() {
                                reset_action = Some("scale");
                                ui.close();
                            }
                        });
                    });
                });
            });

        if !collapsed {
            egui::Frame::NONE
                .inner_margin(Margin::symmetric(10, 6))
                .show(ui, |ui| {
                    let body_w = (card_inner_w - 20.0).max(100.0);
                    ui.set_min_width(body_w);
                    ui.set_max_width(body_w);
                    ui.spacing_mut().item_spacing.y =
                        crate::theme::PROPERTY_PITCH - crate::theme::FIELD_HEIGHT;

                    let pos_row = ui.scope(|ui| {
                        widgets::property_row(ui, &theme, "Position", pos_overridden, |ui| {
                            let (c, m) = widgets::vec3_editor_mixed_drag(
                                ui,
                                &theme,
                                &mut tf.local_position,
                                0.05,
                                tf.pos_mixed,
                            );
                            pos_change = c;
                            pos_axis_mask = m;
                        });
                    });
                    if pos_overridden {
                        pos_row.response.context_menu(|ui| {
                            if ui.button("Revert Position Override").clicked() {
                                revert_prop = Some("m_LocalPosition");
                                ui.close();
                            }
                        });
                    }

                    let rot_row = ui.scope(|ui| {
                        widgets::property_row(ui, &theme, "Rotation", rot_overridden, |ui| {
                            let (c, m) = widgets::vec3_editor_mixed_drag(
                                ui,
                                &theme,
                                &mut tf.local_euler_angles,
                                0.5,
                                tf.rot_mixed,
                            );
                            rot_change = c;
                            rot_axis_mask = m;
                        });
                    });
                    if rot_overridden {
                        rot_row.response.context_menu(|ui| {
                            if ui.button("Revert Rotation Override").clicked() {
                                revert_prop = Some("m_LocalRotation");
                                ui.close();
                            }
                        });
                    }

                    let scale_row = ui.scope(|ui| {
                        widgets::property_row(ui, &theme, "Scale", scale_overridden, |ui| {
                            let (c, m) = widgets::vec3_editor_mixed_drag(
                                ui,
                                &theme,
                                &mut tf.local_scale,
                                0.02,
                                tf.scale_mixed,
                            );
                            scale_change = c;
                            scale_axis_mask = m;
                        });
                    });
                    if scale_overridden {
                        scale_row.response.context_menu(|ui| {
                            if ui.button("Revert Scale Override").clicked() {
                                revert_prop = Some("m_LocalScale");
                                ui.close();
                            }
                        });
                    }
                });
        }
    });

    if toggle_collapse {
        if collapsed {
            state.inspector_collapsed_comps.remove(&collapse_key);
        } else {
            state.inspector_collapsed_comps.insert(collapse_key);
        }
    }

    let make_tf_cmd = |local_position: Option<[f32; 3]>,
                       local_euler_angles: Option<[f32; 3]>,
                       local_scale: Option<[f32; 3]>,
                       pos_mask: u8,
                       rot_mask: u8,
                       scale_mask: u8,
                       undo_name: &str| {
        if extra_go_ids.is_empty() {
            NativeGuiCommand::TransformSet {
                id: go_id.into(),
                space: "local".into(),
                position: None,
                local_position,
                euler_angles: None,
                local_euler_angles,
                local_scale,
                undo_group_name: Some(undo_name.into()),
            }
        } else {
            let mut ids = Vec::with_capacity(1 + extra_go_ids.len());
            ids.push(go_id.to_string());
            ids.extend_from_slice(extra_go_ids);
            NativeGuiCommand::MultiTransformSet {
                ids,
                space: "local".into(),
                local_position,
                local_euler_angles,
                local_scale,
                pos_mask,
                rot_mask,
                scale_mask,
                undo_group_name: Some(undo_name.into()),
            }
        }
    };

    if let Some(action) = reset_action {
        match action {
            "all" => {
                tf.local_position = [0.0; 3];
                tf.local_euler_angles = [0.0; 3];
                tf.local_scale = [1.0; 3];
                tf.pos_mixed = 0;
                tf.rot_mixed = 0;
                tf.scale_mixed = 0;
                bridge.send_command(
                    make_tf_cmd(
                        Some([0.0, 0.0, 0.0]),
                        Some([0.0, 0.0, 0.0]),
                        Some([1.0, 1.0, 1.0]),
                        7,
                        7,
                        7,
                        "Reset Transform",
                    ),
                    "Reset Transform",
                    RefreshFlags::new(false, true, false),
                );
            }
            "pos" => {
                tf.local_position = [0.0; 3];
                tf.pos_mixed = 0;
                bridge.send_command(
                    make_tf_cmd(Some([0.0, 0.0, 0.0]), None, None, 7, 0, 0, "Reset Position"),
                    "Reset Position",
                    RefreshFlags::new(false, true, false),
                );
            }
            "rot" => {
                tf.local_euler_angles = [0.0; 3];
                tf.rot_mixed = 0;
                bridge.send_command(
                    make_tf_cmd(None, Some([0.0, 0.0, 0.0]), None, 0, 7, 0, "Reset Rotation"),
                    "Reset Rotation",
                    RefreshFlags::new(false, true, false),
                );
            }
            "scale" => {
                tf.local_scale = [1.0; 3];
                tf.scale_mixed = 0;
                bridge.send_command(
                    make_tf_cmd(None, None, Some([1.0, 1.0, 1.0]), 0, 0, 7, "Reset Scale"),
                    "Reset Scale",
                    RefreshFlags::new(false, true, false),
                );
            }
            _ => {}
        }
        state.inspected_transform = Some(tf);
        return;
    }

    if let Some(prop_path) = revert_prop {
        bridge.send_command(
            NativeGuiCommand::PrefabOverrideRevert {
                id: go_id.into(),
                target_id: transform_comp_id.map(str::to_string),
                property_path: transform_comp_id.map(|_| prop_path.to_string()),
            },
            "Revert Transform Override",
            RefreshFlags::new(true, true, false),
        );
        return;
    }

    if pos_change.changed || pos_change.stopped {
        let mask = if pos_axis_mask == 0 { 7 } else { pos_axis_mask };
        tf.pos_mixed &= !mask;
        let key = format!("tf::pos::{go_id}");
        commit_coalesced_edit(
            &mut state.active_live_drag,
            bridge,
            &key,
            "Move Transform",
            make_tf_cmd(
                Some(tf.local_position),
                None,
                None,
                mask,
                0,
                0,
                "Move Transform",
            ),
            pos_change,
            RefreshFlags::new(false, true, false),
        );
        state.inspected_transform = Some(tf);
    } else if rot_change.changed || rot_change.stopped {
        let mask = if rot_axis_mask == 0 { 7 } else { rot_axis_mask };
        tf.rot_mixed &= !mask;
        let key = format!("tf::rot::{go_id}");
        commit_coalesced_edit(
            &mut state.active_live_drag,
            bridge,
            &key,
            "Rotate Transform",
            make_tf_cmd(
                None,
                Some(tf.local_euler_angles),
                None,
                0,
                mask,
                0,
                "Rotate Transform",
            ),
            rot_change,
            RefreshFlags::new(false, true, false),
        );
        state.inspected_transform = Some(tf);
    } else if scale_change.changed || scale_change.stopped {
        let mask = if scale_axis_mask == 0 {
            7
        } else {
            scale_axis_mask
        };
        tf.scale_mixed &= !mask;
        let key = format!("tf::scale::{go_id}");
        commit_coalesced_edit(
            &mut state.active_live_drag,
            bridge,
            &key,
            "Scale Transform",
            make_tf_cmd(
                None,
                None,
                Some(tf.local_scale),
                0,
                0,
                mask,
                "Scale Transform",
            ),
            scale_change,
            RefreshFlags::new(false, true, false),
        );
        state.inspected_transform = Some(tf);
    }
}

/// Renders a single Unity `SerializedProp` with full typed drawers, prefab override styling,
/// reorderable arrays/lists, HDR colors, curves, gradients, and object picker trigger.
#[allow(clippy::too_many_arguments)]
pub fn draw_serialized_prop(
    ui: &mut Ui,
    theme: &Theme,
    prop: &mut SerializedProp,
    target: PropTarget<'_>,
    overridden_paths: Option<&HashSet<String>>,
    available_layers: &[(i32, String)],
    object_picker: &mut Option<ObjectPickerState>,
    active_live_drag: &mut Option<LiveDragUndoState>,
    bridge: &EditorBridge,
) {
    draw_serialized_prop_with_label(
        ui,
        theme,
        prop,
        None,
        target,
        overridden_paths,
        available_layers,
        object_picker,
        active_live_drag,
        bridge,
    );
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn draw_float_slider_prop(
    ui: &mut Ui,
    theme: &Theme,
    prop: &mut SerializedProp,
    label: &str,
    range: std::ops::RangeInclusive<f32>,
    target: PropTarget<'_>,
    overridden_paths: Option<&HashSet<String>>,
    active_live_drag: &mut Option<LiveDragUndoState>,
    bridge: &EditorBridge,
) {
    let mut v = prop.value.as_f64().unwrap_or(*range.start() as f64) as f32;
    let overridden = is_path_overridden(overridden_paths, &prop.property_path);
    let mut pending_drag: Option<(Value, DragChange)> = None;
    widgets::property_row(ui, theme, label, overridden, |ui| {
        let val_w = ui.available_width().max(72.0);
        ui.spacing_mut().slider_width = (val_w - 58.0).max(36.0);
        let resp = ui.add(egui::Slider::new(&mut v, range).max_decimals(3));
        let change = DragChange::from_response(&resp);
        if change.changed || change.stopped {
            pending_drag = Some((json!(v), change));
        }
    });
    if let Some((new_val, change)) = pending_drag {
        prop.value = new_val.clone();
        target.commit_coalesced(
            active_live_drag,
            bridge,
            &prop.property_path,
            new_val,
            &format!("Edit {label}"),
            change,
        );
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn draw_int_slider_prop(
    ui: &mut Ui,
    theme: &Theme,
    prop: &mut SerializedProp,
    label: &str,
    range: std::ops::RangeInclusive<i64>,
    target: PropTarget<'_>,
    overridden_paths: Option<&HashSet<String>>,
    active_live_drag: &mut Option<LiveDragUndoState>,
    bridge: &EditorBridge,
) {
    let mut v = prop.value.as_i64().unwrap_or(*range.start());
    let overridden = is_path_overridden(overridden_paths, &prop.property_path);
    let mut pending_drag: Option<(Value, DragChange)> = None;
    widgets::property_row(ui, theme, label, overridden, |ui| {
        ui.add_enabled_ui(!prop.is_read_only, |ui| {
            let val_w = ui.available_width().max(72.0);
            ui.spacing_mut().slider_width = (val_w - 58.0).max(36.0);
            let resp = ui.add(egui::Slider::new(&mut v, range));
            let change = DragChange::from_response(&resp);
            if !prop.is_read_only && (change.changed || change.stopped) {
                pending_drag = Some((json!(v), change));
            }
        });
    });
    if let Some((new_val, change)) = pending_drag {
        prop.value = new_val.clone();
        prop.has_multiple_different_values = false;
        target.commit_coalesced(
            active_live_drag,
            bridge,
            &prop.property_path,
            new_val,
            &format!("Edit {label}"),
            change,
        );
    }
}

#[allow(clippy::too_many_arguments)]
pub(crate) fn draw_serialized_prop_with_label(
    ui: &mut Ui,
    theme: &Theme,
    prop: &mut SerializedProp,
    label_override: Option<&str>,
    target: PropTarget<'_>,
    overridden_paths: Option<&HashSet<String>>,
    available_layers: &[(i32, String)],
    object_picker: &mut Option<ObjectPickerState>,
    active_live_drag: &mut Option<LiveDragUndoState>,
    bridge: &EditorBridge,
) {
    let label = label_override
        .map(str::to_string)
        .or_else(|| prop.inspector_name.clone())
        .unwrap_or_else(|| pretty_prop_label(&prop.name));
    let tooltip = prop.tooltip.as_deref();
    let mixed = prop.has_multiple_different_values;
    let overridden = is_path_overridden(overridden_paths, &prop.property_path);

    // UBP2 Decorators: [Space] and [Header]
    if let Some(space_h) = prop.space_height
        && space_h > 0.0
    {
        ui.add_space(space_h.min(64.0));
    }
    for header in &prop.headers {
        ui.add_space(6.0);
        ui.label(RichText::new(header).size(11.5).strong().color(theme.text));
    }

    let is_scalar_compound = matches!(
        prop.property_type.as_str(),
        "Color"
            | "Vector2"
            | "Vector2Int"
            | "Vector3"
            | "Vector3Int"
            | "Vector4"
            | "Quaternion"
            | "Rect"
            | "RectInt"
            | "Bounds"
            | "BoundsInt"
    );
    if prop.is_array || (!is_scalar_compound && prop.value.is_array()) {
        ui.add_enabled_ui(!prop.is_read_only, |ui| {
            draw_array_prop(
                ui,
                theme,
                prop,
                &label,
                overridden,
                target,
                object_picker,
                bridge,
            );
        });
        return;
    }

    let mut pending_commit: Option<Value> = None;
    let mut pending_drag: Option<(Value, DragChange)> = None;
    let mut open_picker = false;

    let row_resp = ui.add_enabled_ui(!prop.is_read_only, |ui| match prop.property_type.as_str() {
        "Integer" | "ArraySize" => {
            let server_val = prop.value.as_i64().unwrap_or(0);
            let delayed_id =
                egui::Id::NULL.with(("prop_delayed_i64", target.id_key(), &prop.property_path));
            let mut v = if prop.is_delayed {
                ui.data_mut(|d| d.get_temp::<i64>(delayed_id))
                    .unwrap_or(server_val)
            } else {
                server_val
            };
            if matches!(
                target,
                PropTarget::Component {
                    comp_type: "UnityEngine.CapsuleCollider",
                    ..
                }
            ) && prop.property_path == "m_Direction"
                && (0..=2).contains(&v)
            {
                const AXES: [&str; 3] = ["X-Axis", "Y-Axis", "Z-Axis"];
                widgets::property_row_with_tooltip(ui, theme, &label, tooltip, overridden, |ui| {
                    let selected_txt = if mixed { "—" } else { AXES[v as usize] };
                    widgets::field_combo(
                        ui,
                        theme,
                        ("capsule_axis", target.id_key()),
                        selected_txt,
                    )
                    .show_ui(ui, |ui| {
                        for (i, axis) in AXES.iter().enumerate() {
                            if ui.selectable_value(&mut v, i as i64, *axis).changed() {
                                pending_commit = Some(json!(v));
                            }
                        }
                    });
                });
            } else {
                let min_clamp = prop.min_value.map(|m| m.ceil() as i64);
                let range_attr = prop
                    .range
                    .map(|(lo, hi)| (lo.round() as i64, hi.round() as i64));
                let mut value_has_focus = false;
                let mut value_lost_focus = false;
                let change = widgets::property_row_scrub_i64(
                    ui,
                    theme,
                    &label,
                    tooltip,
                    overridden,
                    &mut v,
                    1.0,
                    |ui, val| {
                        let resp = if let Some((lo, hi)) = range_attr {
                            let val_w = ui.available_width().max(60.0);
                            ui.spacing_mut().slider_width = (val_w - 58.0).max(36.0);
                            ui.add(egui::Slider::new(val, lo..=hi.max(lo)))
                        } else {
                            widgets::scalar_drag_i64_mixed(ui, theme, val, 1.0, mixed)
                        };
                        value_has_focus = resp.has_focus();
                        value_lost_focus = resp.lost_focus();
                        DragChange::from_response(&resp)
                    },
                );
                if let Some((lo, hi)) = range_attr {
                    v = v.clamp(lo, hi.max(lo));
                }
                if let Some(mn) = min_clamp {
                    v = v.max(mn);
                }
                if prop.is_delayed {
                    let enter = value_has_focus && ui.input(|i| i.key_pressed(egui::Key::Enter));
                    if change.stopped || value_lost_focus || enter {
                        ui.data_mut(|d| d.remove::<i64>(delayed_id));
                        if mixed || v != server_val {
                            pending_commit = Some(json!(v));
                        }
                    } else if change.changed || change.dragging || value_has_focus {
                        ui.data_mut(|d| d.insert_temp(delayed_id, v));
                    } else {
                        ui.data_mut(|d| d.remove::<i64>(delayed_id));
                    }
                } else if change.changed || change.stopped {
                    pending_drag = Some((json!(v), change));
                }
            }
        }
        "Float" => {
            let server_val = prop.value.as_f64().unwrap_or(0.0) as f32;
            let delayed_id =
                egui::Id::NULL.with(("prop_delayed_f32", target.id_key(), &prop.property_path));
            let mut v = if prop.is_delayed {
                ui.data_mut(|d| d.get_temp::<f32>(delayed_id))
                    .unwrap_or(server_val)
            } else {
                server_val
            };
            let range_attr = prop.range;
            let min_clamp = prop.min_value;
            let use_unit_slider = range_attr.is_none()
                && is_unit_range_prop_name(&prop.name)
                && (-0.01..=1.01).contains(&v);
            let mut value_has_focus = false;
            let mut value_lost_focus = false;
            let change = widgets::property_row_scrub_f32(
                ui,
                theme,
                &label,
                tooltip,
                overridden,
                &mut v,
                0.05,
                |ui, val| {
                    let resp = if let Some((lo, hi)) = range_attr {
                        let val_w = ui.available_width().max(60.0);
                        ui.spacing_mut().slider_width = (val_w - 58.0).max(36.0);
                        ui.add(egui::Slider::new(val, lo..=hi.max(lo)).max_decimals(3))
                    } else if use_unit_slider {
                        let val_w = ui.available_width().max(60.0);
                        ui.spacing_mut().slider_width = (val_w - 58.0).max(36.0);
                        ui.add(egui::Slider::new(val, 0.0..=1.0).max_decimals(3))
                    } else {
                        widgets::scalar_drag_f32_mixed(ui, theme, val, 0.05, 4, mixed)
                    };
                    value_has_focus = resp.has_focus();
                    value_lost_focus = resp.lost_focus();
                    DragChange::from_response(&resp)
                },
            );
            if let Some((lo, hi)) = range_attr {
                v = v.clamp(lo, hi.max(lo));
            }
            if let Some(mn) = min_clamp {
                v = v.max(mn);
            }
            if prop.is_delayed {
                let enter = value_has_focus && ui.input(|i| i.key_pressed(egui::Key::Enter));
                if change.stopped || value_lost_focus || enter {
                    ui.data_mut(|d| d.remove::<f32>(delayed_id));
                    if mixed || v.to_bits() != server_val.to_bits() {
                        pending_commit = Some(json!(v));
                    }
                } else if change.changed || change.dragging || value_has_focus {
                    ui.data_mut(|d| d.insert_temp(delayed_id, v));
                } else {
                    ui.data_mut(|d| d.remove::<f32>(delayed_id));
                }
            } else if change.changed || change.stopped {
                pending_drag = Some((json!(v), change));
            }
        }
        "Boolean" => {
            let mut v = prop.value.as_bool().unwrap_or(false);
            widgets::property_row_with_tooltip(ui, theme, &label, tooltip, overridden, |ui| {
                if widgets::checkbox_mixed(ui, theme, &mut v, mixed, "")
                    .on_hover_text(tooltip.unwrap_or(&label))
                    .changed()
                {
                    pending_commit = Some(Value::Bool(v));
                }
            });
        }
        "String" | "Character" | "Hash128" => {
            let server_val = prop.value.as_str().unwrap_or("");
            let edit_id = egui::Id::NULL.with(("prop_str", target.id_key(), &prop.property_path));
            let mut buf: String = ui
                .data_mut(|d| d.get_temp::<String>(edit_id))
                .unwrap_or_else(|| {
                    if mixed {
                        String::new()
                    } else {
                        server_val.to_string()
                    }
                });
            let mut has_focus = false;
            let mut committed = false;

            if let Some((min_lines, max_lines)) = prop.text_area {
                ui.vertical(|ui| {
                    ui.spacing_mut().item_spacing.y = 3.0;
                    ui.label(
                        RichText::new(&label)
                            .size(crate::theme::LABEL_FONT)
                            .color(if overridden { theme.text } else { theme.text_2 }),
                    )
                    .on_hover_text(tooltip.unwrap_or(&label));
                    let max_h = (max_lines.max(min_lines).clamp(2, 16) as f32) * 16.0 + 10.0;
                    egui::ScrollArea::vertical()
                        .id_salt(("prop_textarea", target.id_key(), &prop.property_path))
                        .max_height(max_h)
                        .show(ui, |ui| {
                            let mut edit = egui::TextEdit::multiline(&mut buf)
                                .desired_width(f32::INFINITY)
                                .desired_rows(min_lines.clamp(2, 12) as usize)
                                .font(egui::FontId::proportional(crate::theme::FIELD_FONT));
                            if mixed {
                                edit = edit.hint_text("—");
                            }
                            let resp = ui.add(edit);
                            has_focus = resp.has_focus();
                            let ctrl_enter = has_focus
                                && ui.input(|i| {
                                    i.modifiers.command && i.key_pressed(egui::Key::Enter)
                                });
                            if (resp.lost_focus() || ctrl_enter)
                                && ((mixed && !buf.is_empty()) || (!mixed && buf != server_val))
                            {
                                committed = true;
                            }
                        });
                });
            } else {
                widgets::property_row_with_tooltip(ui, theme, &label, tooltip, overridden, |ui| {
                    let mut edit = widgets::field_edit(&mut buf);
                    if mixed {
                        edit = edit.hint_text("—");
                    }
                    let resp = ui.add(edit);
                    has_focus = resp.has_focus();
                    if (resp.lost_focus()
                        || (has_focus && ui.input(|i| i.key_pressed(egui::Key::Enter))))
                        && (mixed && !buf.is_empty() || !mixed && buf != server_val)
                    {
                        committed = true;
                    }
                });
            }

            if committed {
                let final_val = if prop.property_type == "Character" {
                    buf.chars()
                        .next()
                        .map(|c| c.to_string())
                        .unwrap_or_default()
                } else {
                    buf.clone()
                };
                pending_commit = Some(Value::String(final_val));
                ui.data_mut(|d| d.remove::<String>(edit_id));
            } else if has_focus {
                ui.data_mut(|d| d.insert_temp(edit_id, buf));
            } else {
                ui.data_mut(|d| d.remove::<String>(edit_id));
            }
        }
        "Enum" => {
            let cur_idx = prop
                .value
                .get("index")
                .and_then(|v| v.as_i64())
                .or_else(|| prop.value.as_i64())
                .unwrap_or(0);
            let cur_int = prop
                .value
                .get("value")
                .and_then(|v| v.as_i64())
                .unwrap_or(cur_idx);
            let cur_name = prop
                .value
                .get("name")
                .and_then(|v| v.as_str())
                .or_else(|| prop.value.as_str())
                .filter(|s| !s.is_empty())
                .map(str::to_string)
                .unwrap_or_else(|| format!("Value ({cur_int})"));

            let options = enum_options_for_prop(prop);
            let enum_values: Vec<i64> = prop
                .value
                .get("enumValues")
                .and_then(|v| v.as_array())
                .map(|arr| arr.iter().filter_map(|x| x.as_i64()).collect())
                .filter(|v: &Vec<i64>| v.len() == options.len())
                .unwrap_or_else(|| (0..options.len()).map(|i| 1i64 << (i.min(62))).collect());

            if prop.is_flags_enum && !options.is_empty() {
                let mut mask = cur_int;
                let summary = if mixed {
                    "—".to_string()
                } else {
                    flags_enum_summary(mask, &options, &enum_values)
                };
                widgets::property_row_with_tooltip(ui, theme, &label, tooltip, overridden, |ui| {
                    widgets::field_combo(
                        ui,
                        theme,
                        ("prop_flags_enum", target.id_key(), &prop.property_path),
                        &summary,
                    )
                    .show_ui(ui, |ui| {
                        if ui
                            .selectable_label(!mixed && mask == 0, "Nothing")
                            .clicked()
                        {
                            mask = 0;
                            pending_commit = Some(json!(mask));
                        }
                        let all_bits: i64 = enum_values
                            .iter()
                            .copied()
                            .filter(|&v| v != -1)
                            .fold(0i64, |acc, v| acc | v);
                        if ui
                            .selectable_label(
                                !mixed
                                    && (mask == -1
                                        || (all_bits != 0 && (mask & all_bits) == all_bits)),
                                "Everything",
                            )
                            .clicked()
                        {
                            mask = -1;
                            pending_commit = Some(json!(mask));
                        }
                        ui.separator();
                        for (opt, &bit) in options.iter().zip(enum_values.iter()) {
                            if bit == 0 || bit == -1 {
                                continue;
                            }
                            let mut set = !mixed && (mask & bit) == bit;
                            if ui.checkbox(&mut set, opt).changed() {
                                if set {
                                    mask |= bit;
                                } else {
                                    mask &= !bit;
                                }
                                pending_commit = Some(json!(mask));
                            }
                        }
                    });
                });
            } else {
                let selected_txt = if mixed { "—" } else { cur_name.as_str() };
                widgets::property_row_with_tooltip(ui, theme, &label, tooltip, overridden, |ui| {
                    widgets::field_combo(
                        ui,
                        theme,
                        ("prop_enum", target.id_key(), &prop.property_path),
                        selected_txt,
                    )
                    .show_ui(ui, |ui| {
                        if !options.is_empty() {
                            for (i, opt) in options.iter().enumerate() {
                                let selected = !mixed
                                    && (opt.eq_ignore_ascii_case(&cur_name) || i as i64 == cur_idx);
                                if ui.selectable_label(selected, opt).clicked() {
                                    pending_commit = Some(json!(opt));
                                }
                            }
                        } else {
                            let mut idx_val = cur_int as i32;
                            ui.label(
                                RichText::new(format!("Current: {cur_name}"))
                                    .size(10.5)
                                    .color(theme.text_3),
                            );
                            ui.horizontal(|ui| {
                                ui.label(RichText::new("Index").size(11.0).color(theme.text_2));
                                if ui
                                    .add(egui::DragValue::new(&mut idx_val).speed(1))
                                    .changed()
                                {
                                    pending_commit = Some(json!(idx_val));
                                }
                            });
                        }
                    });
                });
            }
        }
        "Vector2" => {
            let mut v = json_to_vec2(&prop.value);
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                let change = widgets::vec2_editor_drag(ui, theme, &mut v, 0.05);
                if change.changed || change.stopped {
                    pending_drag = Some((json!({ "x": v[0], "y": v[1] }), change));
                }
            });
        }
        "Vector2Int" => {
            let mut v = json_to_ivec2(&prop.value);
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                let change = widgets::vec2_int_editor_drag(ui, theme, &mut v);
                if change.changed || change.stopped {
                    pending_drag = Some((json!({ "x": v[0], "y": v[1] }), change));
                }
            });
        }
        "Vector3" => {
            let mut v = json_to_vec3(&prop.value);
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                let change = widgets::vec3_editor_drag(ui, theme, &mut v, 0.05);
                if change.changed || change.stopped {
                    pending_drag = Some((json!({ "x": v[0], "y": v[1], "z": v[2] }), change));
                }
            });
        }
        "Vector3Int" => {
            let mut v = json_to_ivec3(&prop.value);
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                let change = widgets::vec3_int_editor_drag(ui, theme, &mut v);
                if change.changed || change.stopped {
                    pending_drag = Some((json!({ "x": v[0], "y": v[1], "z": v[2] }), change));
                }
            });
        }
        "Vector4" | "Quaternion" => {
            let mut v = json_to_vec4(&prop.value);
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                let change = widgets::vec4_editor_drag(ui, theme, &mut v, 0.05);
                if change.changed || change.stopped {
                    pending_drag = Some((
                        json!({ "x": v[0], "y": v[1], "z": v[2], "w": v[3] }),
                        change,
                    ));
                }
            });
        }
        "Rect" => {
            let mut r = json_to_rect(&prop.value);
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                let change = widgets::rect_editor_drag(ui, theme, &mut r, 0.1);
                if change.changed || change.stopped {
                    pending_drag = Some((
                        json!({
                            "x": r[0],
                            "y": r[1],
                            "width": r[2],
                            "height": r[3],
                        }),
                        change,
                    ));
                }
            });
        }
        "RectInt" => {
            let mut r = [
                prop.value.get("x").and_then(|v| v.as_i64()).unwrap_or(0) as i32,
                prop.value.get("y").and_then(|v| v.as_i64()).unwrap_or(0) as i32,
                prop.value
                    .get("width")
                    .and_then(|v| v.as_i64())
                    .unwrap_or(0) as i32,
                prop.value
                    .get("height")
                    .and_then(|v| v.as_i64())
                    .unwrap_or(0) as i32,
            ];
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                let change = widgets::rect_int_editor_drag(ui, theme, &mut r);
                if change.changed || change.stopped {
                    pending_drag = Some((
                        json!({
                            "x": r[0],
                            "y": r[1],
                            "width": r[2],
                            "height": r[3],
                        }),
                        change,
                    ));
                }
            });
        }
        "Bounds" => {
            let mut center = json_to_vec3(prop.value.get("center").unwrap_or(&Value::Null));
            let mut size = json_to_vec3(
                prop.value
                    .get("size")
                    .or_else(|| prop.value.get("extents"))
                    .unwrap_or(&Value::Null),
            );
            let mut change = DragChange::default();
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                let val_w = ui.available_width().max(60.0);
                ui.vertical(|ui| {
                    ui.set_min_width(val_w);
                    ui.set_max_width(val_w);
                    ui.spacing_mut().item_spacing.y = 3.0;
                    ui.label(RichText::new("Center").size(10.0).color(theme.text_3));
                    change = change.merge(widgets::vec3_editor_drag(ui, theme, &mut center, 0.05));
                    ui.label(RichText::new("Size").size(10.0).color(theme.text_3));
                    change = change.merge(widgets::vec3_editor_drag(ui, theme, &mut size, 0.05));
                });
            });
            if change.changed || change.stopped {
                pending_drag = Some((
                    json!({
                        "center": { "x": center[0], "y": center[1], "z": center[2] },
                        "size": { "x": size[0], "y": size[1], "z": size[2] },
                    }),
                    change,
                ));
            }
        }
        "BoundsInt" => {
            let pos_v = prop.value.get("position").unwrap_or(&Value::Null);
            let sz_v = prop.value.get("size").unwrap_or(&Value::Null);
            let mut pos = json_to_ivec3(pos_v);
            let mut sz = json_to_ivec3(sz_v);
            let mut change = DragChange::default();
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                let val_w = ui.available_width().max(60.0);
                ui.vertical(|ui| {
                    ui.set_min_width(val_w);
                    ui.set_max_width(val_w);
                    ui.spacing_mut().item_spacing.y = 3.0;
                    ui.label(RichText::new("Position").size(10.0).color(theme.text_3));
                    change = change.merge(widgets::vec3_int_editor_drag(ui, theme, &mut pos));
                    ui.label(RichText::new("Size").size(10.0).color(theme.text_3));
                    change = change.merge(widgets::vec3_int_editor_drag(ui, theme, &mut sz));
                });
            });
            if change.changed || change.stopped {
                pending_drag = Some((
                    json!({
                        "position": { "x": pos[0], "y": pos[1], "z": pos[2] },
                        "size": { "x": sz[0], "y": sz[1], "z": sz[2] },
                    }),
                    change,
                ));
            }
        }
        "Color" => {
            let rgba = json_to_rgba(&prop.value);
            let lower = prop.name.to_ascii_lowercase();
            let (show_alpha, attr_hdr) = prop.color_usage.unwrap_or((true, false));
            let is_hdr = attr_hdr
                || rgba[0] > 1.0
                || rgba[1] > 1.0
                || rgba[2] > 1.0
                || lower.contains("emission")
                || lower.contains("hdr");
            let popup_id = egui::Id::NULL.with(("color_pop", target.id_key(), &prop.property_path));
            let mut pop_open = ui.data_mut(|d| d.get_temp::<bool>(popup_id).unwrap_or(false));

            widgets::property_row_with_tooltip(ui, theme, &label, tooltip, overridden, |ui| {
                let display_rgba = if show_alpha {
                    rgba
                } else {
                    [rgba[0], rgba[1], rgba[2], 1.0]
                };
                let swatch = widgets::color_swatch_button(ui, theme, display_rgba, is_hdr);
                if mixed {
                    ui.painter().text(
                        swatch.rect.center(),
                        egui::Align2::CENTER_CENTER,
                        "—",
                        egui::FontId::proportional(12.0),
                        Color32::WHITE,
                    );
                }
                if swatch.clicked() {
                    pop_open = !pop_open;
                    ui.data_mut(|d| d.insert_temp(popup_id, pop_open));
                }
            });

            if pop_open {
                let mut open_flag = true;
                let mut edited = rgba;
                let max_rgb = edited[0].max(edited[1]).max(edited[2]);
                let mut intensity = if max_rgb > 1.0 { max_rgb.log2() } else { 0.0 };
                let scale = 2.0f32.powf(intensity).max(1e-4);
                let mut base_rgba = [
                    (edited[0] / scale).clamp(0.0, 1.0),
                    (edited[1] / scale).clamp(0.0, 1.0),
                    (edited[2] / scale).clamp(0.0, 1.0),
                    edited[3].clamp(0.0, 1.0),
                ];
                let mut changed = false;

                egui::Window::new(format!("Color — {label}"))
                    .id(popup_id.with("win"))
                    .open(&mut open_flag)
                    .collapsible(false)
                    .resizable(false)
                    .show(ui.ctx(), |ui| {
                        ui.set_min_width(240.0);
                        ui.horizontal(|ui| {
                            ui.label(RichText::new("Picker").size(11.0).color(theme.text_2));
                            if ui
                                .color_edit_button_rgba_unmultiplied(&mut base_rgba)
                                .changed()
                            {
                                let mult = 2.0f32.powf(intensity);
                                edited = [
                                    base_rgba[0] * mult,
                                    base_rgba[1] * mult,
                                    base_rgba[2] * mult,
                                    if show_alpha { base_rgba[3] } else { 1.0 },
                                ];
                                changed = true;
                            }
                        });
                        ui.add_space(4.0);
                        ui.horizontal(|ui| {
                            ui.label(RichText::new("R").size(10.5).color(theme.sem_x));
                            changed |= ui
                                .add(
                                    egui::DragValue::new(&mut edited[0])
                                        .speed(0.01)
                                        .range(0.0..=100.0),
                                )
                                .changed();
                            ui.label(RichText::new("G").size(10.5).color(theme.sem_y));
                            changed |= ui
                                .add(
                                    egui::DragValue::new(&mut edited[1])
                                        .speed(0.01)
                                        .range(0.0..=100.0),
                                )
                                .changed();
                            ui.label(RichText::new("B").size(10.5).color(theme.sem_z));
                            changed |= ui
                                .add(
                                    egui::DragValue::new(&mut edited[2])
                                        .speed(0.01)
                                        .range(0.0..=100.0),
                                )
                                .changed();
                            if show_alpha {
                                ui.label(RichText::new("A").size(10.5).color(theme.text_2));
                                changed |= ui
                                    .add(
                                        egui::DragValue::new(&mut edited[3])
                                            .speed(0.01)
                                            .range(0.0..=1.0),
                                    )
                                    .changed();
                            }
                        });
                        if is_hdr {
                            ui.add_space(4.0);
                            ui.horizontal(|ui| {
                                ui.label(
                                    RichText::new("HDR Intensity")
                                        .size(11.0)
                                        .color(theme.text_2),
                                );
                                if ui
                                    .add(
                                        egui::Slider::new(&mut intensity, -4.0..=10.0)
                                            .max_decimals(2),
                                    )
                                    .changed()
                                {
                                    let mult = 2.0f32.powf(intensity);
                                    edited[0] = base_rgba[0] * mult;
                                    edited[1] = base_rgba[1] * mult;
                                    edited[2] = base_rgba[2] * mult;
                                    changed = true;
                                }
                            });
                        }
                    });

                if !open_flag {
                    ui.data_mut(|d| d.insert_temp(popup_id, false));
                }
                if changed {
                    pending_commit = Some(json!({
                        "r": edited[0],
                        "g": edited[1],
                        "b": edited[2],
                        "a": if show_alpha { edited[3] } else { 1.0 },
                    }));
                }
            }
        }
        "LayerMask" => {
            let mut mask = prop.value.as_i64().unwrap_or(0) as i32;
            let summary = layer_mask_summary(mask, available_layers);
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                widgets::field_combo(
                    ui,
                    theme,
                    ("prop_layermask", target.id_key(), &prop.property_path),
                    summary,
                )
                .show_ui(ui, |ui| {
                    if ui.selectable_label(mask == 0, "Nothing").clicked() {
                        mask = 0;
                        pending_commit = Some(json!(mask));
                    }
                    if ui.selectable_label(mask == -1, "Everything").clicked() {
                        mask = -1;
                        pending_commit = Some(json!(mask));
                    }
                    ui.separator();
                    for &(idx, ref layer_name) in available_layers {
                        if !(0..32).contains(&idx) {
                            continue;
                        }
                        let bit = 1i32 << idx;
                        let mut set = (mask & bit) != 0;
                        if ui
                            .checkbox(&mut set, format!("{idx}: {layer_name}"))
                            .changed()
                        {
                            if set {
                                mask |= bit;
                            } else {
                                mask &= !bit;
                            }
                            pending_commit = Some(json!(mask));
                        }
                    }
                });
            });
        }
        "ObjectReference" => {
            let expected_type = clean_object_type_name(&prop.type_name);
            let is_missing = prop
                .value
                .get("missing")
                .and_then(|v| v.as_bool())
                .unwrap_or(false)
                || (prop.value.is_object()
                    && prop
                        .value
                        .get("name")
                        .and_then(|v| v.as_str())
                        .unwrap_or("")
                        .is_empty()
                    && prop
                        .value
                        .get("instanceId")
                        .and_then(|v| v.as_i64())
                        .unwrap_or(0)
                        != 0);
            let assigned_name = prop
                .value
                .get("name")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .or_else(|| {
                    prop.value
                        .get("assetPath")
                        .and_then(|v| v.as_str())
                        .and_then(|p| p.rsplit('/').next())
                });
            let is_assigned = !prop.value.is_null() && (assigned_name.is_some() || is_missing);
            let display = if is_missing {
                format!("Missing ({expected_type})")
            } else if let Some(name) = assigned_name {
                name.to_owned()
            } else {
                format!("None ({expected_type})")
            };

            let active_drag = ui.ctx().data(|d| {
                d.get_temp::<InspectorDragPayload>(
                    egui::Id::NULL.with("unbound_inspector_drag_payload"),
                )
            });
            let drag_compatible = active_drag
                .as_ref()
                .map(|p| is_drag_compatible_with_object_field(p, &expected_type));
            let pointer_pos = ui.input(|i| i.pointer.hover_pos());
            let pointer_released = ui.input(|i| i.pointer.any_released());

            widgets::property_row_with_tooltip(ui, theme, &label, tooltip, overridden, |ui| {
                // Predict drop rect before painting so valid/invalid highlight appears immediately on hover.
                let next_rect = egui::Rect::from_min_size(
                    ui.cursor().min,
                    vec2(
                        ui.available_width().max(crate::theme::FIELD_HEIGHT),
                        crate::theme::FIELD_HEIGHT,
                    ),
                );
                let visible_rect = next_rect.intersect(ui.clip_rect());
                let pointer_over = !prop.is_read_only
                    && pointer_pos.is_some_and(|p| {
                        visible_rect.is_positive()
                            && visible_rect.contains(p)
                            && ui.ctx().layer_id_at(p) == Some(ui.layer_id())
                    });
                let drop_hl = match (pointer_over, drag_compatible) {
                    (true, Some(true)) => ObjectDropHighlight::Valid,
                    (true, Some(false)) => ObjectDropHighlight::Invalid,
                    _ => ObjectDropHighlight::None,
                };
                let (field, obj_res) = widgets::object_field_ex(
                    ui,
                    theme,
                    ui.available_width(),
                    &display,
                    is_missing,
                    is_assigned,
                    mixed,
                    drop_hl,
                );
                if pointer_over
                    && pointer_released
                    && drag_compatible == Some(true)
                    && let Some(payload) = &active_drag
                {
                    let drop_val = match payload {
                        InspectorDragPayload::HierarchyObject { id, .. } => {
                            Value::String(id.clone())
                        }
                        InspectorDragPayload::ProjectAsset { path, .. } => {
                            Value::String(path.clone())
                        }
                        InspectorDragPayload::ProjectSubAsset {
                            object_id, path, ..
                        } => Value::String(if !object_id.is_empty() {
                            object_id.clone()
                        } else {
                            path.clone()
                        }),
                    };
                    pending_commit = Some(drop_val);
                    ui.ctx().data_mut(|d| {
                        d.insert_temp(egui::Id::NULL.with("unbound_inspector_drop_consumed"), true);
                    });
                } else if obj_res.picker_clicked || (obj_res.body_clicked && !is_assigned) {
                    open_picker = true;
                } else if obj_res.body_clicked && is_assigned && !mixed {
                    let ping_key = egui::Id::NULL.with("unbound_inspector_ping_req");
                    if let Some(asset_path) = prop
                        .value
                        .get("assetPath")
                        .and_then(|v| v.as_str())
                        .filter(|s| !s.is_empty())
                    {
                        ui.ctx().data_mut(|d| {
                            d.insert_temp(
                                ping_key,
                                ObjectPingRequest::AssetPath {
                                    path: asset_path.to_string(),
                                    name: display.clone(),
                                },
                            );
                        });
                    } else if let Some(inst_id) =
                        prop.value.get("instanceId").and_then(|v| v.as_i64())
                        && inst_id != 0
                    {
                        ui.ctx().data_mut(|d| {
                            d.insert_temp(
                                ping_key,
                                ObjectPingRequest::SceneInstance {
                                    instance_id: inst_id,
                                    name: display.clone(),
                                },
                            );
                        });
                    }
                }
                if is_assigned {
                    field.on_hover_text(&expected_type).context_menu(|ui| {
                        if ui.button("Clear Reference").clicked() {
                            pending_commit = Some(Value::Null);
                            ui.close();
                        }
                    });
                }
            });
        }
        "AnimationCurve" => {
            let keys = extract_curve_keys(&prop.value);
            let pop_id = egui::Id::NULL.with(("curve_pop", target.id_key(), &prop.property_path));
            let mut pop_open = ui.data_mut(|d| d.get_temp::<bool>(pop_id).unwrap_or(false));
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                if widgets::curve_preview(ui, theme, &keys, 24.0)
                    .on_hover_text("Click to edit AnimationCurve keyframes")
                    .clicked()
                {
                    pop_open = !pop_open;
                    ui.data_mut(|d| d.insert_temp(pop_id, pop_open));
                }
            });
            if pop_open {
                let mut open_flag = true;
                let mut edited_keys = if keys.is_empty() {
                    vec![(0.0, 0.0), (1.0, 1.0)]
                } else {
                    keys
                };
                let mut changed = false;
                egui::Window::new(format!("Curve — {label}"))
                    .id(pop_id.with("win"))
                    .open(&mut open_flag)
                    .collapsible(false)
                    .resizable(false)
                    .show(ui.ctx(), |ui| {
                        ui.set_min_width(250.0);
                        widgets::curve_preview(ui, theme, &edited_keys, 76.0);
                        ui.add_space(6.0);
                        ui.horizontal(|ui| {
                            if ui.small_button("Linear").clicked() {
                                edited_keys = vec![(0.0, 0.0), (1.0, 1.0)];
                                changed = true;
                            }
                            if ui.small_button("Constant 1").clicked() {
                                edited_keys = vec![(0.0, 1.0), (1.0, 1.0)];
                                changed = true;
                            }
                            if ui.small_button("Ease").clicked() {
                                edited_keys = vec![(0.0, 0.0), (0.5, 0.5), (1.0, 1.0)];
                                changed = true;
                            }
                            if ui.small_button("+ Key").clicked() {
                                let last_t = edited_keys.last().map(|k| k.0).unwrap_or(0.0);
                                edited_keys.push((last_t + 0.5, 0.5));
                                changed = true;
                            }
                        });
                        ui.add_space(4.0);
                        let mut remove_idx = None;
                        for (i, (t, v)) in edited_keys.iter_mut().enumerate() {
                            ui.horizontal(|ui| {
                                ui.label(
                                    RichText::new(format!("#{i}"))
                                        .size(10.5)
                                        .color(theme.text_3),
                                );
                                ui.label(RichText::new("t").size(10.5).color(theme.text_2));
                                changed |= ui.add(egui::DragValue::new(t).speed(0.02)).changed();
                                ui.label(RichText::new("v").size(10.5).color(theme.text_2));
                                changed |= ui.add(egui::DragValue::new(v).speed(0.02)).changed();
                                if ui.small_button("×").clicked() {
                                    remove_idx = Some(i);
                                }
                            });
                        }
                        if let Some(ri) = remove_idx
                            && edited_keys.len() > 1
                        {
                            edited_keys.remove(ri);
                            changed = true;
                        }
                    });
                if !open_flag {
                    ui.data_mut(|d| d.insert_temp(pop_id, false));
                }
                if changed {
                    let keys_json: Vec<Value> = edited_keys
                        .iter()
                        .map(|&(t, v)| json!({ "time": t, "value": v }))
                        .collect();
                    pending_commit = Some(json!({ "keys": keys_json }));
                }
            }
        }
        "Gradient" => {
            let stops = extract_gradient_stops(&prop.value);
            let pop_id = egui::Id::NULL.with(("grad_pop", target.id_key(), &prop.property_path));
            let mut pop_open = ui.data_mut(|d| d.get_temp::<bool>(pop_id).unwrap_or(false));
            widgets::property_row(ui, theme, &label, overridden, |ui| {
                if widgets::gradient_preview(ui, theme, &stops, 20.0)
                    .on_hover_text("Click to edit Gradient stops")
                    .clicked()
                {
                    pop_open = !pop_open;
                    ui.data_mut(|d| d.insert_temp(pop_id, pop_open));
                }
            });
            if pop_open {
                let mut open_flag = true;
                let mut edited_stops = if stops.is_empty() {
                    vec![(0.0, [1.0, 1.0, 1.0, 1.0]), (1.0, [0.0, 0.0, 0.0, 1.0])]
                } else {
                    stops
                };
                let mut changed = false;
                egui::Window::new(format!("Gradient — {label}"))
                    .id(pop_id.with("win"))
                    .open(&mut open_flag)
                    .collapsible(false)
                    .resizable(false)
                    .show(ui.ctx(), |ui| {
                        ui.set_min_width(250.0);
                        widgets::gradient_preview(ui, theme, &edited_stops, 28.0);
                        ui.add_space(6.0);
                        let mut remove_idx = None;
                        let stop_count = edited_stops.len();
                        for (i, (t, col)) in edited_stops.iter_mut().enumerate() {
                            ui.horizontal(|ui| {
                                changed |= ui.color_edit_button_rgba_unmultiplied(col).changed();
                                ui.label(RichText::new("t").size(10.5).color(theme.text_2));
                                changed |= ui
                                    .add(egui::Slider::new(t, 0.0..=1.0).max_decimals(2))
                                    .changed();
                                if stop_count > 2 && ui.small_button("×").clicked() {
                                    remove_idx = Some(i);
                                }
                            });
                        }
                        if let Some(ri) = remove_idx {
                            edited_stops.remove(ri);
                            changed = true;
                        }
                        if edited_stops.len() < 8 && ui.small_button("+ Add Color Stop").clicked() {
                            edited_stops.push((0.5, [0.5, 0.5, 0.5, 1.0]));
                            edited_stops.sort_by(|a, b| a.0.total_cmp(&b.0));
                            changed = true;
                        }
                    });
                if !open_flag {
                    ui.data_mut(|d| d.insert_temp(pop_id, false));
                }
                if changed {
                    let color_keys: Vec<Value> = edited_stops
                        .iter()
                        .map(|&(t, c)| {
                            json!({
                                "time": t,
                                "color": { "r": c[0], "g": c[1], "b": c[2], "a": c[3] }
                            })
                        })
                        .collect();
                    let alpha_keys: Vec<Value> = edited_stops
                        .iter()
                        .map(|&(t, c)| json!({ "time": t, "alpha": c[3] }))
                        .collect();
                    pending_commit = Some(json!({
                        "colorKeys": color_keys,
                        "alphaKeys": alpha_keys,
                    }));
                }
            }
        }
        _ => {
            let is_managed_ref =
                prop.is_serialize_reference || prop.property_type == "ManagedReference";
            if let Some(map) = prop.value.as_object()
                && (!map.is_empty() || is_managed_ref)
            {
                let fold_id =
                    egui::Id::NULL.with(("prop_struct", target.id_key(), &prop.property_path));
                let mut open = ui.data_mut(|d| d.get_temp::<bool>(fold_id).unwrap_or(false));
                let hdr = ui.horizontal(|ui| {
                    let ico = if open {
                        IconKind::ChevronDown
                    } else {
                        IconKind::ChevronRight
                    };
                    widgets::icon_widget(ui, 11.0, ico, theme.text_3);
                    let lbl_r = ui.add(
                        egui::Label::new(RichText::new(&label).size(11.5).color(if overridden {
                            theme.text
                        } else {
                            theme.text_2
                        }))
                        .truncate()
                        .sense(Sense::click()),
                    );
                    if is_managed_ref {
                        let badge_txt = if let Some(cur) = prop.managed_ref_current_type.as_deref()
                        {
                            cur.rsplit('.').next().unwrap_or(cur).to_string()
                        } else if let Some(base) = prop.managed_ref_base_type.as_deref() {
                            format!("Null ({})", base.rsplit('.').next().unwrap_or(base))
                        } else {
                            "SerializeReference".to_string()
                        };
                        widgets::pill_badge(
                            ui,
                            theme.elevated,
                            theme.sem_prefab,
                            theme.border_strong,
                            &badge_txt,
                            true,
                        );
                    }
                    lbl_r
                });
                if hdr.inner.clicked() {
                    open = !open;
                    ui.data_mut(|d| d.insert_temp(fold_id, open));
                }
                if open {
                    let entries: Vec<(String, Value)> =
                        map.iter().map(|(k, v)| (k.clone(), v.clone())).collect();
                    ui.indent(fold_id, |ui| {
                        if entries.is_empty() {
                            ui.label(
                                RichText::new("Null managed reference")
                                    .size(10.5)
                                    .italics()
                                    .color(theme.text_3),
                            );
                        }
                        for (sub_k, sub_v) in entries {
                            let mut sub_prop = SerializedProp {
                                property_path: format!("{}.{}", prop.property_path, sub_k),
                                name: sub_k,
                                property_type: infer_json_prop_type(&sub_v).to_string(),
                                type_name: String::new(),
                                is_array: sub_v.is_array(),
                                value: sub_v,
                                ..Default::default()
                            };
                            draw_serialized_prop(
                                ui,
                                theme,
                                &mut sub_prop,
                                target,
                                overridden_paths,
                                available_layers,
                                object_picker,
                                active_live_drag,
                                bridge,
                            );
                        }
                    });
                }
            } else if is_managed_ref {
                let badge_txt = if let Some(cur) = prop.managed_ref_current_type.as_deref() {
                    cur.rsplit('.').next().unwrap_or(cur).to_string()
                } else if let Some(base) = prop.managed_ref_base_type.as_deref() {
                    format!("Null ({})", base.rsplit('.').next().unwrap_or(base))
                } else {
                    "Null".to_string()
                };
                widgets::property_row_with_tooltip(ui, theme, &label, tooltip, overridden, |ui| {
                    widgets::pill_badge(
                        ui,
                        theme.elevated,
                        theme.sem_prefab,
                        theme.border_strong,
                        &badge_txt,
                        true,
                    );
                });
            } else {
                let text = if mixed {
                    "—".to_string()
                } else {
                    compact_value_preview(&prop.value)
                };
                widgets::property_row_with_tooltip(ui, theme, &label, tooltip, overridden, |ui| {
                    ui.add(
                        egui::Label::new(RichText::new(text).size(11.0).color(theme.text_3))
                            .truncate(),
                    );
                });
            }
        }
    });

    // Right-click Prefab Override Revert / Apply menu.
    if overridden
        && let PropTarget::Component {
            go_id,
            comp_id,
            is_prefab_instance: true,
            ..
        } = target
    {
        let prop_path = prop.property_path.clone();
        row_resp.response.context_menu(|ui| {
            if ui.button("Revert Override").clicked() {
                bridge.send_command(
                    NativeGuiCommand::PrefabOverrideRevert {
                        id: go_id.into(),
                        target_id: Some(comp_id.into()),
                        property_path: Some(prop_path.clone()),
                    },
                    "Revert Override",
                    RefreshFlags::new(true, true, false),
                );
                ui.close();
            }
            if ui.button("Apply Override to Prefab").clicked() {
                bridge.send_command(
                    NativeGuiCommand::PrefabOverrideApply {
                        id: go_id.into(),
                        target_id: Some(comp_id.into()),
                        property_path: Some(prop_path.clone()),
                    },
                    "Apply Override",
                    RefreshFlags::new(true, true, false),
                );
                ui.close();
            }
        });
    }

    if !prop.is_read_only && open_picker {
        open_picker_for(
            object_picker,
            bridge,
            target.picker_target(),
            prop.property_path.clone(),
            clean_object_type_name(&prop.type_name),
        );
    }

    if prop.is_read_only {
        return;
    }

    if let Some((new_val, change)) = pending_drag {
        prop.value = new_val.clone();
        prop.has_multiple_different_values = false;
        target.commit_coalesced(
            active_live_drag,
            bridge,
            &prop.property_path,
            new_val,
            &format!("Edit {label}"),
            change,
        );
    } else if let Some(new_val) = pending_commit {
        prop.has_multiple_different_values = false;
        if prop.property_type == "Enum"
            && let Value::Object(map) = &mut prop.value
        {
            if let Some(opt_str) = new_val.as_str() {
                let resolved_idx = map
                    .get("enumNames")
                    .and_then(|v| v.as_array())
                    .and_then(|arr| {
                        arr.iter().position(|n| {
                            n.as_str().is_some_and(|s| s.eq_ignore_ascii_case(opt_str))
                        })
                    })
                    .map(|i| i as i64);
                map.insert("name".into(), Value::String(opt_str.to_string()));
                if let Some(idx) = resolved_idx {
                    map.insert("index".into(), json!(idx));
                    map.insert("value".into(), json!(idx));
                }
            } else if let Some(idx) = new_val.as_i64() {
                map.insert("index".into(), json!(idx));
                map.insert("value".into(), json!(idx));
            }
        } else {
            prop.value = new_val.clone();
        }
        target.commit(
            bridge,
            &prop.property_path,
            new_val,
            &format!("Edit {label}"),
        );
    }
}

/// Unity `ReorderableList`-style drawer for serialized arrays/lists:
/// - Clean header row: foldout + label on left, right-aligned `Size` integer box on right.
/// - Framed list container with drag-reorder grip (`≡`), element label, and exact remaining-width
///   value control so `ObjectField` + `◎` picker NEVER overlap at any Inspector width.
/// - Compact bottom-right `[ + | - ]` footer tab attached to the list frame.
#[allow(clippy::too_many_arguments)]
fn draw_array_prop(
    ui: &mut Ui,
    theme: &Theme,
    prop: &mut SerializedProp,
    label: &str,
    overridden: bool,
    target: PropTarget<'_>,
    object_picker: &mut Option<ObjectPickerState>,
    bridge: &EditorBridge,
) {
    let mut items: Vec<Value> = prop.value.as_array().cloned().unwrap_or_default();
    let fold_id = egui::Id::NULL.with(("prop_array", target.id_key(), &prop.property_path));
    let sel_id = fold_id.with("selected_idx");
    let drag_id = fold_id.with("dragging_idx");
    let default_open = prop.name == "m_Materials" && items.len() <= 8;
    let mut open = ui.data_mut(|d| d.get_temp::<bool>(fold_id).unwrap_or(default_open));
    let mut selected_idx: Option<usize> = ui.data_mut(|d| d.get_temp::<usize>(sel_id));
    if selected_idx.is_some_and(|i| i >= items.len()) {
        selected_idx = None;
    }
    let mut dirty = false;

    let full_w = ui.available_width().max(120.0);
    let row_start = ui.cursor().min;

    // 1. Header Row: [v] Label                                     [Size]
    let hdr_resp = ui.horizontal(|ui| {
        ui.set_min_width(full_w);
        ui.set_max_width(full_w);
        ui.spacing_mut().item_spacing.x = 5.0;
        let ico = if open {
            IconKind::ChevronDown
        } else {
            IconKind::ChevronRight
        };
        let chev = widgets::icon_widget(ui, 11.0, ico, theme.text_3).interact(Sense::click());

        let size_box_w = 48.0;
        let lbl_w = (full_w - 11.0 - 5.0 - size_box_w - 8.0).max(40.0);
        let lbl = ui
            .allocate_ui_with_layout(
                vec2(lbl_w, crate::theme::FIELD_HEIGHT),
                egui::Layout::left_to_right(egui::Align::Center),
                |ui| {
                    ui.set_max_width(lbl_w);
                    let lbl_rt = if overridden {
                        RichText::new(label)
                            .size(crate::theme::LABEL_FONT)
                            .strong()
                            .color(theme.text)
                    } else {
                        RichText::new(label)
                            .size(crate::theme::LABEL_FONT)
                            .color(theme.text_2)
                    };
                    ui.add(egui::Label::new(lbl_rt).truncate().sense(Sense::click()))
                },
            )
            .inner;
        if chev.clicked() || lbl.clicked() {
            open = !open;
            ui.data_mut(|d| d.insert_temp(fold_id, open));
        }

        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            let mut size = items.len() as i64;
            let sz_changed = ui
                .allocate_ui_with_layout(
                    vec2(size_box_w, crate::theme::FIELD_HEIGHT),
                    egui::Layout::left_to_right(egui::Align::Center),
                    |ui| {
                        widgets::scalar_drag_i64(ui, theme, &mut size, 0.2)
                            .on_hover_text("Array Size")
                            .changed()
                    },
                )
                .inner;
            if sz_changed {
                let target_len = size.clamp(0, 512) as usize;
                while items.len() < target_len {
                    items.push(default_array_element(&items, &prop.type_name));
                }
                items.truncate(target_len);
                dirty = true;
            }
        });
    });

    if overridden {
        let bar = egui::Rect::from_min_max(
            pos2(row_start.x - 6.0, hdr_resp.response.rect.top() + 1.0),
            pos2(row_start.x - 3.5, hdr_resp.response.rect.bottom() - 1.0),
        );
        ui.painter()
            .rect_filled(bar, CornerRadius::same(1), theme.sem_override);
    }

    if open {
        let mut move_from_to: Option<(usize, usize)> = None;
        let mut duplicate_idx: Option<usize> = None;
        let mut remove_idx: Option<usize> = None;
        let mut clear_ref_idx: Option<usize> = None;
        let len = items.len();

        let mut dragging_idx: Option<usize> = ui.data_mut(|d| d.get_temp::<usize>(drag_id));
        let pointer_pos = ui.input(|i| i.pointer.interact_pos());
        let pointer_released = ui.input(|i| i.pointer.primary_released());
        let mut row_rects: Vec<egui::Rect> = Vec::with_capacity(len);

        // 2. Framed List Body + 3. Flush Unity-style bottom-right `[ + | - ]` footer tab
        let body_frame_w = full_w;
        ui.vertical(|ui| {
            ui.spacing_mut().item_spacing.y = 0.0;
            egui::Frame::NONE
                .fill(theme.panel_alt)
                .stroke(egui::Stroke::new(1.0, theme.border))
                .corner_radius(CornerRadius {
                    nw: 4,
                    ne: 4,
                    sw: 4,
                    se: 0,
                })
                .inner_margin(Margin::symmetric(6, 5))
                .show(ui, |ui| {
                    let inner_w = (body_frame_w - 12.0).max(100.0);
                    ui.set_min_width(inner_w);
                    ui.set_max_width(inner_w);
                    ui.spacing_mut().item_spacing.y = 3.0;

                    if items.is_empty() {
                        ui.allocate_ui_with_layout(
                            vec2(inner_w, crate::theme::FIELD_HEIGHT),
                            egui::Layout::centered_and_justified(egui::Direction::LeftToRight),
                            |ui| {
                                ui.label(
                                    RichText::new("List is Empty")
                                        .size(11.0)
                                        .italics()
                                        .color(theme.text_3),
                                );
                            },
                        );
                    } else {
                        let grip_w = 14.0;
                        let spacing = 5.0;
                        let elem_lbl_w = (inner_w * 0.24).round().clamp(48.0, 64.0);
                        let val_w = (inner_w - grip_w - elem_lbl_w - spacing * 2.0).max(52.0);

                        for (i, item) in items.iter_mut().enumerate() {
                            let is_selected = selected_idx == Some(i);
                            let row_top = ui.cursor().min;
                            let row_bg_rect = egui::Rect::from_min_size(
                                row_top - vec2(3.0, 1.0),
                                vec2(inner_w + 6.0, crate::theme::FIELD_HEIGHT + 2.0),
                            );
                            if is_selected {
                                ui.painter().rect_filled(
                                    row_bg_rect,
                                    CornerRadius::same(3),
                                    theme.selected,
                                );
                            }

                            let row_out = ui.horizontal(|ui| {
                                ui.set_min_width(inner_w);
                                ui.set_max_width(inner_w);
                                ui.spacing_mut().item_spacing.x = spacing;

                                // Left: Reorder drag grip (≡)
                                let (grip_rect, grip_resp) = ui.allocate_exact_size(
                                    vec2(grip_w, crate::theme::FIELD_HEIGHT),
                                    Sense::click_and_drag(),
                                );
                                let grip_col = if grip_resp.hovered() || dragging_idx == Some(i) {
                                    theme.text
                                } else {
                                    theme.text_3
                                };
                                let cy = grip_rect.center().y;
                                let x0 = grip_rect.left() + 2.0;
                                let x1 = grip_rect.right() - 2.0;
                                ui.painter().line_segment(
                                    [pos2(x0, cy - 2.5), pos2(x1, cy - 2.5)],
                                    egui::Stroke::new(1.25, grip_col),
                                );
                                ui.painter().line_segment(
                                    [pos2(x0, cy + 2.5), pos2(x1, cy + 2.5)],
                                    egui::Stroke::new(1.25, grip_col),
                                );
                                if grip_resp.drag_started() {
                                    dragging_idx = Some(i);
                                    selected_idx = Some(i);
                                    ui.data_mut(|d| d.insert_temp(drag_id, i));
                                }
                                if grip_resp.clicked() {
                                    selected_idx = Some(i);
                                }

                                // Middle: Compact Element label
                                let lbl_resp = ui
                                    .allocate_ui_with_layout(
                                        vec2(elem_lbl_w, crate::theme::FIELD_HEIGHT),
                                        egui::Layout::left_to_right(egui::Align::Center),
                                        |ui| {
                                            ui.set_max_width(elem_lbl_w);
                                            ui.add(
                                                egui::Label::new(
                                                    RichText::new(format!("Element {i}"))
                                                        .size(11.0)
                                                        .color(if is_selected {
                                                            theme.text
                                                        } else {
                                                            theme.text_2
                                                        }),
                                                )
                                                .truncate()
                                                .sense(Sense::click()),
                                            )
                                        },
                                    )
                                    .inner;
                                if lbl_resp.clicked() {
                                    selected_idx = Some(i);
                                }

                                // Right: Value control inside EXACT remaining width (zero overlap!)
                                let changed = ui
                                    .allocate_ui_with_layout(
                                        vec2(val_w, crate::theme::FIELD_HEIGHT),
                                        egui::Layout::left_to_right(egui::Align::Center),
                                        |ui| {
                                            ui.set_min_width(val_w);
                                            ui.set_max_width(val_w);
                                            draw_array_element_inline(
                                                ui,
                                                theme,
                                                item,
                                                val_w,
                                                target,
                                                &prop.property_path,
                                                i,
                                                &prop.type_name,
                                                object_picker,
                                                bridge,
                                                &mut clear_ref_idx,
                                            )
                                        },
                                    )
                                    .inner;
                                if changed {
                                    selected_idx = Some(i);
                                    dirty = true;
                                }

                                grip_resp.union(lbl_resp)
                            });

                            row_rects.push(row_out.response.rect);

                            // Right-click context menu for Move Up / Move Down / Duplicate / Delete
                            row_out.inner.context_menu(|ui| {
                                if ui
                                    .add_enabled(i > 0, egui::Button::new("Move Up"))
                                    .clicked()
                                {
                                    move_from_to = Some((i, i - 1));
                                    ui.close();
                                }
                                if ui
                                    .add_enabled(i + 1 < len, egui::Button::new("Move Down"))
                                    .clicked()
                                {
                                    move_from_to = Some((i, i + 1));
                                    ui.close();
                                }
                                ui.separator();
                                if ui.button("Duplicate Array Element").clicked() {
                                    duplicate_idx = Some(i);
                                    ui.close();
                                }
                                if ui.button("Delete Array Element").clicked() {
                                    remove_idx = Some(i);
                                    ui.close();
                                }
                            });
                        }

                        // Live drag-to-reorder drop indicator & commit
                        if let Some(src) = dragging_idx
                            && src < row_rects.len()
                        {
                            let primary_down = ui.input(|i| i.pointer.primary_down());
                            if let Some(pos) = pointer_pos {
                                let mut insert_slot = len;
                                let mut indicator_y = row_rects[len - 1].bottom();
                                for (idx, r) in row_rects.iter().enumerate() {
                                    if pos.y < r.center().y {
                                        insert_slot = idx;
                                        indicator_y = r.top();
                                        break;
                                    }
                                }
                                let line_x0 = row_rects[0].left();
                                let line_x1 = row_rects[0].right();
                                ui.painter().line_segment(
                                    [pos2(line_x0, indicator_y), pos2(line_x1, indicator_y)],
                                    egui::Stroke::new(2.0, theme.sem_prefab),
                                );
                                if pointer_released || !primary_down {
                                    let target = reorder_target_index(src, insert_slot, len);
                                    if target != src {
                                        move_from_to = Some((src, target));
                                    }
                                    ui.data_mut(|d| d.remove::<usize>(drag_id));
                                }
                            } else if pointer_released || !primary_down {
                                ui.data_mut(|d| d.remove::<usize>(drag_id));
                            }
                        }
                    }
                });

            // 3. Unity-style compact bottom-right `[ + | - ]` footer tab attached to the frame
            ui.horizontal(|ui| {
                ui.set_min_width(full_w);
                ui.set_max_width(full_w);
                ui.with_layout(egui::Layout::right_to_left(egui::Align::TOP), |ui| {
                    egui::Frame::NONE
                        .fill(theme.panel_alt)
                        .stroke(egui::Stroke::new(1.0, theme.border))
                        .corner_radius(CornerRadius {
                            nw: 0,
                            ne: 0,
                            sw: 4,
                            se: 4,
                        })
                        .inner_margin(Margin::symmetric(3, 1))
                        .show(ui, |ui| {
                            ui.spacing_mut().item_spacing.x = 2.0;
                            let remove_btn = ui
                                .add_enabled(
                                    !items.is_empty(),
                                    egui::Button::new(RichText::new("−").size(12.0).color(
                                        if items.is_empty() {
                                            theme.text_3
                                        } else {
                                            theme.text
                                        },
                                    ))
                                    .frame(false)
                                    .min_size(vec2(20.0, 17.0)),
                                )
                                .on_hover_text("Remove Selected or Last Element");
                            if remove_btn.clicked() {
                                remove_idx = Some(selected_idx.unwrap_or(items.len() - 1));
                            }
                            let add_btn = ui
                                .add(
                                    egui::Button::new(
                                        RichText::new("+").size(12.0).color(theme.text),
                                    )
                                    .frame(false)
                                    .min_size(vec2(20.0, 17.0)),
                                )
                                .on_hover_text("Add Element to List");
                            if add_btn.clicked() {
                                let sample = default_array_element(&items, &prop.type_name);
                                items.push(sample);
                                selected_idx = Some(items.len() - 1);
                                dirty = true;
                            }
                        });
                });
            });
        });

        if let Some(idx) = clear_ref_idx
            && idx < items.len()
        {
            items[idx] = Value::Null;
            dirty = true;
        }
        if let Some((from, to)) = move_from_to
            && from < items.len()
            && to < items.len()
            && from != to
        {
            let elem = items.remove(from);
            items.insert(to, elem);
            selected_idx = Some(to);
            dirty = true;
        }
        if let Some(idx) = duplicate_idx
            && idx < items.len()
        {
            let cloned = items[idx].clone();
            items.insert(idx + 1, cloned);
            selected_idx = Some(idx + 1);
            dirty = true;
        }
        if let Some(idx) = remove_idx
            && idx < items.len()
        {
            items.remove(idx);
            selected_idx = if items.is_empty() {
                None
            } else {
                Some(idx.min(items.len() - 1))
            };
            dirty = true;
        }
    }

    ui.data_mut(|d| {
        if let Some(idx) = selected_idx {
            d.insert_temp(sel_id, idx);
        } else {
            d.remove::<usize>(sel_id);
        }
    });

    if dirty {
        let new_val = Value::Array(items);
        prop.value = new_val.clone();
        target.commit(
            bridge,
            &prop.property_path,
            new_val,
            &format!("Edit {label}"),
        );
    }
}

#[allow(clippy::too_many_arguments)]
fn draw_array_element_inline(
    ui: &mut Ui,
    theme: &Theme,
    item: &mut Value,
    width: f32,
    target: PropTarget<'_>,
    parent_path: &str,
    index: usize,
    type_name: &str,
    object_picker: &mut Option<ObjectPickerState>,
    bridge: &EditorBridge,
    clear_ref_idx: &mut Option<usize>,
) -> bool {
    match item {
        Value::Bool(b) => ui.checkbox(b, "").changed(),
        Value::Number(n) => {
            if let Some(mut iv) = n.as_i64() {
                let changed = widgets::scalar_drag_i64(ui, theme, &mut iv, 1.0).changed();
                if changed {
                    *item = json!(iv);
                    return true;
                }
            } else if let Some(fv) = n.as_f64() {
                let mut f = fv as f32;
                let changed = widgets::scalar_drag_f32(ui, theme, &mut f, 0.05, 3).changed();
                if changed {
                    *item = json!(f);
                    return true;
                }
            }
            false
        }
        Value::String(s) => {
            let resp = ui.add(widgets::field_edit(s).desired_width(width.max(40.0)));
            resp.lost_focus() || (resp.has_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter)))
        }
        Value::Null => {
            let elem_path = format!("{parent_path}.Array.data[{index}]");
            let expected = clean_object_type_name(type_name);
            let display = if expected.is_empty() || expected == "Object" {
                "None".to_string()
            } else {
                format!("None ({expected})")
            };
            if widgets::object_field(ui, theme, width, &display, false, false).clicked() {
                open_picker_for(
                    object_picker,
                    bridge,
                    target.picker_target(),
                    elem_path,
                    expected,
                );
            }
            false
        }
        Value::Object(map) => {
            if map.contains_key("r") && map.contains_key("g") && map.contains_key("b") {
                let mut rgba = json_to_rgba(&Value::Object(map.clone()));
                if ui.color_edit_button_rgba_unmultiplied(&mut rgba).changed() {
                    *item = json!({ "r": rgba[0], "g": rgba[1], "b": rgba[2], "a": rgba[3] });
                    return true;
                }
                false
            } else if map.contains_key("x") && map.contains_key("y") && map.contains_key("z") {
                let mut v = json_to_vec3(&Value::Object(map.clone()));
                if widgets::vec3_editor(ui, theme, &mut v, 0.05) {
                    *item = json!({ "x": v[0], "y": v[1], "z": v[2] });
                    return true;
                }
                false
            } else if let Some(name) = map.get("name").and_then(|v| v.as_str()) {
                let elem_path = format!("{parent_path}.Array.data[{index}]");
                let missing = map.get("missing").and_then(Value::as_bool).unwrap_or(false);
                let assigned = !name.is_empty() || missing;
                let expected = clean_object_type_name(type_name);
                let display = if missing {
                    format!("Missing ({expected})")
                } else if name.is_empty() {
                    format!("None ({expected})")
                } else {
                    name.to_string()
                };
                let field = widgets::object_field(ui, theme, width, &display, missing, assigned);
                if field.clicked() {
                    open_picker_for(
                        object_picker,
                        bridge,
                        target.picker_target(),
                        elem_path,
                        expected,
                    );
                }
                if assigned {
                    field.context_menu(|ui| {
                        if ui.button("Clear Reference").clicked() {
                            *clear_ref_idx = Some(index);
                            ui.close();
                        }
                    });
                }
                false
            } else {
                ui.add(
                    egui::Label::new(
                        RichText::new(compact_value_preview(item))
                            .size(10.5)
                            .color(theme.text_3),
                    )
                    .truncate(),
                );
                false
            }
        }
        _ => {
            ui.add(
                egui::Label::new(
                    RichText::new(compact_value_preview(item))
                        .size(10.5)
                        .color(theme.text_3),
                )
                .truncate(),
            );
            false
        }
    }
}

pub fn handle_picker_event(
    events: &mut Vec<crate::imgui_stream::GuiEvent>,
    picker: &mut Option<ObjectPickerState>,
    bridge: &EditorBridge,
    target: impl FnOnce() -> PickerTarget,
) {
    if let Some(pos) = events.iter().position(|event| event.kind == "pick") {
        let event = events.remove(pos);
        open_picker_for(
            picker,
            bridge,
            target(),
            event.control_id,
            event.value.as_str().unwrap_or("Object").to_owned(),
        );
    }
}

fn open_picker_for(
    slot: &mut Option<ObjectPickerState>,
    bridge: &EditorBridge,
    target: PickerTarget,
    property_path: String,
    expected_type: String,
) {
    let mut picker = ObjectPickerState {
        target,
        property_path,
        expected_type,
        search: String::new(),
        active_tab: ObjectPickerTab::Assets,
        query_id: 0,
        results: Vec::new(),
    };
    search_picker(&mut picker, bridge);
    *slot = Some(picker);
}

fn search_picker(picker: &mut ObjectPickerState, bridge: &EditorBridge) {
    use std::sync::atomic::{AtomicU64, Ordering};
    static NEXT_QUERY: AtomicU64 = AtomicU64::new(1);
    picker.query_id = NEXT_QUERY.fetch_add(1, Ordering::Relaxed);
    picker.results.clear();
    let asset_type = (!picker.expected_type.is_empty() && picker.expected_type != "Object")
        .then(|| picker.expected_type.clone());
    bridge.request_native(NativeGuiRequest::AssetFind {
        query_id: picker.query_id,
        query: (!picker.search.is_empty()).then(|| picker.search.clone()),
        asset_type,
        limit: 200,
    });
}

/// Renders the floating searchable Object Picker modal when `state.object_picker` is active.
pub fn show_object_picker_modal(
    ctx: &egui::Context,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    let Some(mut picker) = state.object_picker.take() else {
        return;
    };
    let theme = state.theme.clone();
    let mut open = true;
    let mut picked_value: Option<Value> = None;
    let mut trigger_search = false;

    let title = if picker.expected_type.is_empty() {
        "Select Object".to_string()
    } else {
        format!("Select {}", picker.expected_type)
    };

    egui::Window::new(title)
        .id(egui::Id::NULL.with("unbound_object_picker_modal"))
        .open(&mut open)
        .collapsible(false)
        .resizable(true)
        .default_size(vec2(380.0, 420.0))
        .anchor(egui::Align2::CENTER_CENTER, vec2(0.0, 0.0))
        .show(ctx, |ui| {
            if widgets::search_field(
                ui,
                &theme,
                &mut picker.search,
                "Search assets or scene objects...",
            ) {
                trigger_search = true;
            }
            ui.add_space(6.0);

            let query_lower = picker.search.trim().to_ascii_lowercase();
            let type_lower = picker.expected_type.to_ascii_lowercase();
            let is_scene_candidate_type = matches!(
                picker.target,
                PickerTarget::Component(_) | PickerTarget::MultiComponent(_)
            ) && matches!(
                type_lower.as_str(),
                "" | "object"
                    | "gameobject"
                    | "transform"
                    | "component"
                    | "monobehaviour"
                    | "behaviour"
                    | "camera"
                    | "light"
                    | "rigidbody"
                    | "collider"
                    | "audiosource"
                    | "animator"
                    | "recttransform"
            );

            if is_scene_candidate_type {
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 6.0;
                    if ui
                        .selectable_label(
                            picker.active_tab == ObjectPickerTab::Assets,
                            RichText::new("Assets").size(11.5),
                        )
                        .clicked()
                    {
                        picker.active_tab = ObjectPickerTab::Assets;
                    }
                    if ui
                        .selectable_label(
                            picker.active_tab == ObjectPickerTab::Scene,
                            RichText::new("Scene").size(11.5),
                        )
                        .clicked()
                    {
                        picker.active_tab = ObjectPickerTab::Scene;
                    }
                });
                ui.add_space(4.0);
            } else {
                picker.active_tab = ObjectPickerTab::Assets;
            }

            // Merge RPC `asset_find` results with local cached `state.assets` fallback.
            let asset_items: Vec<&AssetEntry> = if !picker.results.is_empty() {
                picker
                    .results
                    .iter()
                    .filter(|a| !a.is_folder)
                    .filter(|a| {
                        query_lower.is_empty()
                            || a.name.to_ascii_lowercase().contains(&query_lower)
                            || a.path.to_ascii_lowercase().contains(&query_lower)
                    })
                    .collect()
            } else {
                state
                    .assets
                    .iter()
                    .filter(|a| !a.is_folder)
                    .filter(|a| {
                        type_lower.is_empty()
                            || type_lower == "object"
                            || a.short_type.to_ascii_lowercase().contains(&type_lower)
                            || a.asset_type.to_ascii_lowercase().contains(&type_lower)
                            || (type_lower == "gameobject"
                                && a.path.to_ascii_lowercase().ends_with(".prefab"))
                    })
                    .filter(|a| {
                        query_lower.is_empty()
                            || a.name.to_ascii_lowercase().contains(&query_lower)
                            || a.path.to_ascii_lowercase().contains(&query_lower)
                    })
                    .take(200)
                    .collect()
            };

            egui::ScrollArea::vertical()
                .id_salt("object_picker_scroll")
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 2.0;

                    // None option
                    let none_resp = egui::Frame::NONE
                        .fill(theme.panel_alt)
                        .corner_radius(theme.small_radius())
                        .inner_margin(Margin::symmetric(8, 5))
                        .show(ui, |ui| {
                            ui.set_width(ui.available_width());
                            ui.label(
                                RichText::new("None")
                                    .size(11.5)
                                    .italics()
                                    .color(theme.text_2),
                            );
                        })
                        .response
                        .interact(Sense::click());
                    if none_resp.clicked() {
                        picked_value = Some(Value::Null);
                    }

                    // Scene GameObjects when Scene tab is active
                    if is_scene_candidate_type && picker.active_tab == ObjectPickerTab::Scene {
                        let scene_gos = state.all_gameobjects_flat();
                        let matching_gos: Vec<_> = scene_gos
                            .into_iter()
                            .filter(|go| {
                                query_lower.is_empty()
                                    || go.name.to_ascii_lowercase().contains(&query_lower)
                                    || go.path.to_ascii_lowercase().contains(&query_lower)
                            })
                            .filter(|go| {
                                type_lower.is_empty()
                                    || type_lower == "object"
                                    || type_lower == "gameobject"
                                    || type_lower == "transform"
                                    || go.components.iter().any(|c| {
                                        c.short_name.to_ascii_lowercase().contains(&type_lower)
                                            || c.type_name
                                                .to_ascii_lowercase()
                                                .contains(&type_lower)
                                    })
                            })
                            .take(60)
                            .collect();

                        if !matching_gos.is_empty() {
                            ui.add_space(4.0);
                            ui.label(
                                RichText::new("SCENE OBJECTS")
                                    .size(9.5)
                                    .strong()
                                    .color(theme.text_3),
                            );
                            for go in matching_gos {
                                let resp = egui::Frame::NONE
                                    .fill(Color32::TRANSPARENT)
                                    .corner_radius(theme.small_radius())
                                    .inner_margin(Margin::symmetric(8, 4))
                                    .show(ui, |ui| {
                                        ui.set_width(ui.available_width());
                                        ui.horizontal(|ui| {
                                            let (ico, col) = if go.is_prefab_instance {
                                                (IconKind::Prefab, theme.sem_prefab)
                                            } else {
                                                (IconKind::Cube, theme.text_2)
                                            };
                                            widgets::icon_widget(ui, 13.0, ico, col);
                                            ui.label(
                                                RichText::new(&go.name)
                                                    .size(11.5)
                                                    .color(theme.text),
                                            );
                                            ui.with_layout(
                                                egui::Layout::right_to_left(egui::Align::Center),
                                                |ui| {
                                                    ui.add(
                                                        egui::Label::new(
                                                            RichText::new(&go.path)
                                                                .size(10.0)
                                                                .color(theme.text_3),
                                                        )
                                                        .truncate(),
                                                    );
                                                },
                                            );
                                        });
                                    })
                                    .response
                                    .interact(Sense::click());
                                if resp.hovered() {
                                    ui.painter().rect_filled(
                                        resp.rect,
                                        theme.small_radius(),
                                        theme.sem_prefab.linear_multiply(0.12),
                                    );
                                }
                                if resp.clicked() {
                                    picked_value = Some(json!(go.id));
                                }
                            }
                        }
                    }

                    // Project Assets when Assets tab is active
                    if picker.active_tab == ObjectPickerTab::Assets {
                        ui.add_space(4.0);
                        ui.label(
                            RichText::new(format!("ASSETS ({})", asset_items.len()))
                                .size(9.5)
                                .strong()
                                .color(theme.text_3),
                        );
                        for asset in asset_items {
                            let (ico, col) = widgets::asset_icon_and_color(
                                &asset.asset_type,
                                &asset.path,
                                asset.is_folder,
                                &theme,
                            );
                            let resp = egui::Frame::NONE
                                .fill(Color32::TRANSPARENT)
                                .corner_radius(theme.small_radius())
                                .inner_margin(Margin::symmetric(8, 4))
                                .show(ui, |ui| {
                                    ui.set_width(ui.available_width());
                                    ui.horizontal(|ui| {
                                        widgets::icon_widget(ui, 13.0, ico, col);
                                        ui.vertical(|ui| {
                                            ui.spacing_mut().item_spacing.y = 0.0;
                                            ui.label(
                                                RichText::new(&asset.name)
                                                    .size(11.5)
                                                    .color(theme.text),
                                            );
                                            ui.label(
                                                RichText::new(&asset.path)
                                                    .size(9.5)
                                                    .color(theme.text_3),
                                            );
                                        });
                                    });
                                })
                                .response
                                .interact(Sense::click());
                            if resp.hovered() {
                                ui.painter().rect_filled(
                                    resp.rect,
                                    theme.small_radius(),
                                    theme.sem_prefab.linear_multiply(0.12),
                                );
                            }
                            if resp.clicked() {
                                picked_value = Some(json!(asset.path));
                            }
                        }
                    }
                });
        });

    if let Some(val) = picked_value {
        let gui_events = || {
            [crate::imgui_stream::GuiEvent {
                control_id: picker.property_path.clone(),
                kind: "change".into(),
                value: if val.is_null() {
                    Value::Null
                } else {
                    json!({"assetPath": val})
                },
            }]
        };
        match picker.target {
            PickerTarget::Asset(asset_path) => bridge.send_command(
                NativeGuiCommand::AssetPropertySet {
                    path: asset_path,
                    property_path: picker.property_path,
                    value: val,
                    save: true,
                },
                "Assign Asset Reference",
                RefreshFlags::new(false, true, true),
            ),
            PickerTarget::Component(comp_id) => bridge.send_command(
                NativeGuiCommand::PropertySet {
                    target_id: comp_id,
                    property_path: picker.property_path,
                    value: val,
                    undo_group_name: None,
                },
                "Assign Object Reference",
                RefreshFlags::new(false, true, false),
            ),
            PickerTarget::MultiComponent(target_ids) => bridge.send_command(
                NativeGuiCommand::MultiPropertySet {
                    target_ids,
                    property_path: picker.property_path,
                    value: val,
                    undo_group_name: None,
                },
                "Assign Object Reference",
                RefreshFlags::new(false, true, false),
            ),
            PickerTarget::Window(window_id) => {
                bridge.request_native(crate::bridge::NativeGuiRequest::CustomWindowEvents {
                    instance_id: crate::bridge::parse_instance_id_from_handle(&window_id)
                        .unwrap_or(0),
                    window_id,
                    width: 0.0,
                    height: 0.0,
                    events: gui_events().into(),
                })
            }
            PickerTarget::Inspector { go_id, comp_id } => {
                bridge.request_native(crate::bridge::NativeGuiRequest::InspectorCustomGuiEvents {
                    go_id,
                    instance_id: crate::bridge::parse_instance_id_from_handle(&comp_id)
                        .unwrap_or(0),
                    extra_instance_ids: Vec::new(),
                    view_width: state.inspector_body_width.max(120.0),
                    comp_id,
                    events: gui_events().into(),
                })
            }
        }
        state.object_picker = None;
        return;
    }

    if !open {
        state.object_picker = None;
        return;
    }

    if trigger_search {
        search_picker(&mut picker, bridge);
    }
    state.object_picker = Some(picker);
}

// ── Helpers ──────────────────────────────────────────────────────────────────────────────────────

fn is_unit_range_prop_name(name: &str) -> bool {
    let lower = name.to_ascii_lowercase();
    lower.contains("alpha")
        || lower.contains("volume")
        || lower.contains("metallic")
        || lower.contains("smoothness")
        || lower.contains("glossiness")
        || lower.contains("opacity")
        || lower.contains("spatialblend")
        || lower.contains("fillamount")
        || lower.contains("normalized")
}

fn clean_object_type_name(raw: &str) -> String {
    let s = raw.trim();
    if let Some(inner) = s.strip_prefix("PPtr<$").and_then(|r| r.strip_suffix('>')) {
        return inner.to_string();
    }
    if let Some(inner) = s.strip_prefix("PPtr<").and_then(|r| r.strip_suffix('>')) {
        return inner.to_string();
    }
    if s.is_empty() {
        "Object".to_string()
    } else {
        s.rsplit('.').next().unwrap_or(s).to_string()
    }
}

fn layer_mask_summary(mask: i32, layers: &[(i32, String)]) -> String {
    if mask == 0 {
        return "Nothing".to_string();
    }
    if mask == -1 {
        return "Everything".to_string();
    }
    let mut names = Vec::new();
    for &(idx, ref name) in layers {
        if (0..32).contains(&idx) && (mask & (1i32 << idx)) != 0 {
            names.push(name.as_str());
            if names.len() >= 3 {
                break;
            }
        }
    }
    if names.is_empty() {
        format!("Mixed (0x{mask:X})")
    } else {
        names.join(", ")
    }
}

fn enum_options_for_prop(prop: &SerializedProp) -> Vec<String> {
    if let Some(arr) = prop.value.get("enumNames").and_then(|v| v.as_array()) {
        let names: Vec<String> = arr
            .iter()
            .filter_map(|v| v.as_str().map(str::to_string))
            .collect();
        if !names.is_empty() {
            return names;
        }
    }
    let lower_name = prop.name.to_ascii_lowercase();
    let lower_type = prop.type_name.to_ascii_lowercase();
    let static_opts: &[&str] = if lower_type.contains("shadowcastingmode")
        || lower_name.contains("castshadows")
    {
        &["Off", "On", "TwoSided", "ShadowsOnly"]
    } else if lower_type.contains("lighttype") {
        &["Spot", "Directional", "Point", "Area"]
    } else if lower_type.contains("lightshadows") || lower_name.contains("shadows") {
        &["None", "Hard", "Soft"]
    } else if lower_type.contains("cameraclearflags") || lower_name.contains("clearflags") {
        &["Skybox", "SolidColor", "Depth", "Nothing"]
    } else if lower_type.contains("rendermode") || lower_name.contains("rendermode") {
        &["ScreenSpaceOverlay", "ScreenSpaceCamera", "WorldSpace"]
    } else if lower_type.contains("collisiondetectionmode")
        || lower_name.contains("collisiondetection")
    {
        &[
            "Discrete",
            "Continuous",
            "ContinuousDynamic",
            "ContinuousSpeculative",
        ]
    } else if lower_type.contains("rigidbodyinterpolation") || lower_name.contains("interpolate") {
        &["None", "Interpolate", "Extrapolate"]
    } else if lower_type.contains("rolloffmode") || lower_name.contains("rolloffmode") {
        &["Logarithmic", "Linear", "Custom"]
    } else if lower_type.contains("wrapmode") || lower_name.contains("wrapmode") {
        &["Default", "Once", "Loop", "PingPong", "ClampForever"]
    } else if lower_type.contains("scalemode") || lower_name.contains("uiscalemode") {
        &[
            "ConstantPixelSize",
            "ScaleWithScreenSize",
            "ConstantPhysicalSize",
        ]
    } else if lower_name.contains("screenmatchmode") {
        &["MatchWidthOrHeight", "Expand", "Shrink"]
    } else if lower_name.contains("cullingmode") {
        &["AlwaysAnimate", "CullUpdateTransforms", "CullCompletely"]
    } else if lower_name.contains("updatemode") {
        &["Normal", "Fixed", "UnscaledTime"]
    } else if lower_name.contains("drawmode") {
        &["Simple", "Sliced", "Tiled"]
    } else if lower_name.contains("maskinteraction") {
        &["None", "VisibleInsideMask", "VisibleOutsideMask"]
    } else if lower_name.contains("fillmethod") {
        &[
            "Horizontal",
            "Vertical",
            "Radial90",
            "Radial180",
            "Radial360",
        ]
    } else if lower_name == "m_type" {
        &["Spot", "Directional", "Point", "Area"]
    } else {
        &[]
    };
    static_opts.iter().map(|s| (*s).to_string()).collect()
}

fn default_array_element(existing: &[Value], type_name: &str) -> Value {
    if let Some(first) = existing.last() {
        return match first {
            Value::Bool(_) => Value::Bool(false),
            Value::Number(n) => {
                if n.is_i64() {
                    json!(0)
                } else {
                    json!(0.0)
                }
            }
            Value::String(_) => Value::String(String::new()),
            Value::Null => Value::Null,
            Value::Object(map) => {
                if map.contains_key("r") && map.contains_key("g") {
                    json!({ "r": 1.0, "g": 1.0, "b": 1.0, "a": 1.0 })
                } else if map.contains_key("x") && map.contains_key("y") && map.contains_key("z") {
                    json!({ "x": 0.0, "y": 0.0, "z": 0.0 })
                } else {
                    Value::Null
                }
            }
            Value::Array(_) => Value::Array(Vec::new()),
        };
    }
    let lower = type_name.to_ascii_lowercase();
    if lower.contains("int") {
        json!(0)
    } else if lower.contains("float") || lower.contains("single") || lower.contains("double") {
        json!(0.0)
    } else if lower.contains("bool") {
        Value::Bool(false)
    } else if lower.contains("string") {
        Value::String(String::new())
    } else {
        Value::Null
    }
}

fn infer_json_prop_type(v: &Value) -> &'static str {
    match v {
        Value::Bool(_) => "Boolean",
        Value::Number(n) => {
            if n.is_i64() || n.is_u64() {
                "Integer"
            } else {
                "Float"
            }
        }
        Value::String(_) => "String",
        Value::Object(m) => {
            if m.contains_key("r") && m.contains_key("g") && m.contains_key("b") {
                "Color"
            } else if m.contains_key("x")
                && m.contains_key("y")
                && m.contains_key("z")
                && m.contains_key("w")
            {
                "Vector4"
            } else if m.contains_key("x") && m.contains_key("y") && m.contains_key("z") {
                "Vector3"
            } else if m.contains_key("x") && m.contains_key("y") && m.contains_key("width") {
                "Rect"
            } else if m.contains_key("x") && m.contains_key("y") {
                "Vector2"
            } else if m.contains_key("center") && m.contains_key("size") {
                "Bounds"
            } else if m.contains_key("instanceId") || m.contains_key("assetPath") {
                "ObjectReference"
            } else {
                "Generic"
            }
        }
        _ => "Generic",
    }
}

fn compact_value_preview(v: &Value) -> String {
    match v {
        Value::Null => "None".into(),
        Value::Bool(b) => b.to_string(),
        Value::Number(n) => n.to_string(),
        Value::String(s) => s.clone(),
        Value::Array(a) => format!("[{} items]", a.len()),
        Value::Object(m) => {
            if let Some(name) = m.get("name").and_then(|x| x.as_str())
                && !name.is_empty()
            {
                return name.to_string();
            }
            format!("{{{} fields}}", m.len())
        }
    }
}

fn json_to_vec2(v: &Value) -> [f32; 2] {
    if let Some(arr) = v.as_array() {
        return [
            arr.first().and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
            arr.get(1).and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
        ];
    }
    [
        v.get("x").and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
        v.get("y").and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
    ]
}

fn json_to_ivec2(v: &Value) -> [i32; 2] {
    if let Some(arr) = v.as_array() {
        return [
            arr.first().and_then(|x| x.as_i64()).unwrap_or(0) as i32,
            arr.get(1).and_then(|y| y.as_i64()).unwrap_or(0) as i32,
        ];
    }
    [
        v.get("x").and_then(|x| x.as_i64()).unwrap_or(0) as i32,
        v.get("y").and_then(|y| y.as_i64()).unwrap_or(0) as i32,
    ]
}

fn json_to_vec3(v: &Value) -> [f32; 3] {
    if let Some(arr) = v.as_array() {
        return [
            arr.first().and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
            arr.get(1).and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
            arr.get(2).and_then(|z| z.as_f64()).unwrap_or(0.0) as f32,
        ];
    }
    [
        v.get("x").and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
        v.get("y").and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
        v.get("z").and_then(|z| z.as_f64()).unwrap_or(0.0) as f32,
    ]
}

fn json_to_ivec3(v: &Value) -> [i32; 3] {
    if let Some(arr) = v.as_array() {
        return [
            arr.first().and_then(|x| x.as_i64()).unwrap_or(0) as i32,
            arr.get(1).and_then(|y| y.as_i64()).unwrap_or(0) as i32,
            arr.get(2).and_then(|z| z.as_i64()).unwrap_or(0) as i32,
        ];
    }
    [
        v.get("x").and_then(|x| x.as_i64()).unwrap_or(0) as i32,
        v.get("y").and_then(|y| y.as_i64()).unwrap_or(0) as i32,
        v.get("z").and_then(|z| z.as_i64()).unwrap_or(0) as i32,
    ]
}

fn json_to_vec4(v: &Value) -> [f32; 4] {
    if let Some(arr) = v.as_array() {
        return [
            arr.first().and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
            arr.get(1).and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
            arr.get(2).and_then(|z| z.as_f64()).unwrap_or(0.0) as f32,
            arr.get(3).and_then(|w| w.as_f64()).unwrap_or(0.0) as f32,
        ];
    }
    [
        v.get("x").and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
        v.get("y").and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
        v.get("z").and_then(|z| z.as_f64()).unwrap_or(0.0) as f32,
        v.get("w").and_then(|w| w.as_f64()).unwrap_or(0.0) as f32,
    ]
}

fn json_to_rect(v: &Value) -> [f32; 4] {
    if let Some(arr) = v.as_array() {
        return [
            arr.first().and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
            arr.get(1).and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
            arr.get(2).and_then(|w| w.as_f64()).unwrap_or(0.0) as f32,
            arr.get(3).and_then(|h| h.as_f64()).unwrap_or(0.0) as f32,
        ];
    }
    [
        v.get("x").and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
        v.get("y").and_then(|y| y.as_f64()).unwrap_or(0.0) as f32,
        v.get("width").and_then(|w| w.as_f64()).unwrap_or(0.0) as f32,
        v.get("height").and_then(|h| h.as_f64()).unwrap_or(0.0) as f32,
    ]
}

fn json_to_rgba(v: &Value) -> [f32; 4] {
    if let Some(arr) = v.as_array() {
        return [
            arr.first().and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
            arr.get(1).and_then(|g| g.as_f64()).unwrap_or(1.0) as f32,
            arr.get(2).and_then(|b| b.as_f64()).unwrap_or(1.0) as f32,
            arr.get(3).and_then(|a| a.as_f64()).unwrap_or(1.0) as f32,
        ];
    }
    [
        v.get("r").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
        v.get("g").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
        v.get("b").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
        v.get("a").and_then(|x| x.as_f64()).unwrap_or(1.0) as f32,
    ]
}

fn extract_curve_keys(v: &Value) -> Vec<(f32, f32)> {
    let Some(arr) = v.get("keys").and_then(|k| k.as_array()) else {
        return Vec::new();
    };
    arr.iter()
        .map(|k| {
            (
                k.get("time").and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
                k.get("value").and_then(|x| x.as_f64()).unwrap_or(0.0) as f32,
            )
        })
        .collect()
}

fn extract_gradient_stops(v: &Value) -> Vec<(f32, [f32; 4])> {
    let Some(arr) = v.get("colorKeys").and_then(|k| k.as_array()) else {
        return Vec::new();
    };
    let alpha_keys = v.get("alphaKeys").and_then(|k| k.as_array());
    arr.iter()
        .enumerate()
        .map(|(i, k)| {
            let t = k.get("time").and_then(|x| x.as_f64()).unwrap_or(0.0) as f32;
            let mut rgba = json_to_rgba(k.get("color").unwrap_or(&Value::Null));
            if let Some(a) = alpha_keys
                .and_then(|ak| ak.get(i))
                .and_then(|entry| entry.get("alpha"))
                .and_then(|x| x.as_f64())
            {
                rgba[3] = a as f32;
            }
            (t, rgba)
        })
        .collect()
}

/// Maps a `ReorderableList` drop insertion slot (`0..=len`, before row `insert_slot`) into the
/// post-`remove(src)` insertion index for `items.insert(target, elem)`.
pub(crate) fn reorder_target_index(src: usize, insert_slot: usize, len: usize) -> usize {
    if len == 0 {
        return 0;
    }
    let clamped = insert_slot.min(len);
    if clamped > src {
        (clamped - 1).min(len - 1)
    } else {
        clamped.min(len - 1)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::Arc;
    use unbound_mcp::SharedState;

    #[test]
    fn live_drag_coalesces_into_single_undo_group_and_commits_on_release() {
        let bridge = EditorBridge::new(Arc::new(SharedState::new()));
        let mut drag_state: Option<LiveDragUndoState> = None;

        let make_pos = |x: f32| NativeGuiCommand::TransformSet {
            id: "go1".into(),
            space: "local".into(),
            position: None,
            local_position: Some([x, 0.0, 0.0]),
            euler_angles: None,
            local_euler_angles: None,
            local_scale: None,
            undo_group_name: None,
        };
        let refresh = RefreshFlags::new(false, true, false);

        // Control 1: pressing and releasing without changing value emits zero requests.
        commit_coalesced_edit(
            &mut drag_state,
            &bridge,
            "tf::pos::go1",
            "Move Transform",
            make_pos(0.0),
            DragChange {
                changed: false,
                dragging: true,
                stopped: false,
            },
            refresh,
        );
        commit_coalesced_edit(
            &mut drag_state,
            &bridge,
            "tf::pos::go1",
            "Move Transform",
            make_pos(0.0),
            DragChange {
                changed: false,
                dragging: false,
                stopped: true,
            },
            refresh,
        );
        assert!(bridge.pop_native_command().is_none());
        assert!(drag_state.is_none());

        // 10 rapid drag frames -> 1 undo_begin_group + coalesced preview (no hierarchy/inspector spam).
        for step in 1..=10 {
            commit_coalesced_edit(
                &mut drag_state,
                &bridge,
                "tf::pos::go1",
                "Move Transform",
                make_pos(step as f32),
                DragChange {
                    changed: true,
                    dragging: true,
                    stopped: false,
                },
                refresh,
            );
        }
        assert!(drag_state.as_ref().is_some_and(|d| d.undo_group_open));

        // Release on final value (even with changed=false on release frame) commits final value + 1 undo_end_group.
        commit_coalesced_edit(
            &mut drag_state,
            &bridge,
            "tf::pos::go1",
            "Move Transform",
            make_pos(10.0),
            DragChange {
                changed: false,
                dragging: false,
                stopped: true,
            },
            refresh,
        );
        assert!(drag_state.is_none());

        let mut drained = Vec::new();
        while let Some(cmd) = bridge.pop_native_command() {
            drained.push(cmd);
        }
        let kinds: Vec<&str> = drained.iter().map(|c| c.command.kind_key()).collect();
        assert_eq!(
            kinds,
            vec!["undo_begin_group", "transform_set", "undo_end_group"]
        );
        assert!(matches!(
            &drained[0].command,
            NativeGuiCommand::UndoBeginGroup { name } if name == "Move Transform"
        ));
        assert!(matches!(
            &drained[1].command,
            NativeGuiCommand::TransformSet {
                local_position: Some([x, 0.0, 0.0]),
                ..
            } if (*x - 10.0).abs() < 1e-4
        ));
        assert_eq!(drained[1].refresh, refresh);
        assert!(matches!(
            &drained[2].command,
            NativeGuiCommand::UndoEndGroup { collapse: true }
        ));

        // Control 2: discrete edit (typing + Enter) commits immediately without undo_begin_group.
        commit_coalesced_edit(
            &mut drag_state,
            &bridge,
            "tf::pos::go1",
            "Move Transform",
            make_pos(25.0),
            DragChange {
                changed: true,
                dragging: false,
                stopped: false,
            },
            refresh,
        );
        let discrete = bridge.pop_native_command().expect("discrete commit");
        assert!(matches!(
            discrete.command,
            NativeGuiCommand::TransformSet {
                local_position: Some([x, 0.0, 0.0]),
                ..
            } if (x - 25.0).abs() < 1e-4
        ));
        assert!(bridge.pop_native_command().is_none());

        // Control 3: abandoned drag closes open undo group when pointer is released elsewhere.
        commit_coalesced_edit(
            &mut drag_state,
            &bridge,
            "tf::rot::go1",
            "Rotate Transform",
            NativeGuiCommand::TransformSet {
                id: "go1".into(),
                space: "local".into(),
                position: None,
                local_position: None,
                euler_angles: None,
                local_euler_angles: Some([0.0, 30.0, 0.0]),
                local_scale: None,
                undo_group_name: None,
            },
            DragChange {
                changed: true,
                dragging: true,
                stopped: false,
            },
            refresh,
        );
        finish_live_drag_if_pointer_up(&mut drag_state, false, &bridge);
        assert!(drag_state.is_none());
        let mut after_abandon = Vec::new();
        while let Some(cmd) = bridge.pop_native_command() {
            after_abandon.push(cmd.command.kind_key());
        }
        assert_eq!(
            after_abandon,
            vec!["undo_begin_group", "transform_set", "undo_end_group"]
        );

        // Control 4: Asset property live drags skip disk saves during drag (save=false)
        // and write to disk (save=true) on release and on abandoned pointer-up.
        let asset_target = PropTarget::Asset {
            asset_path: "Assets/Config.asset",
        };
        asset_target.commit_coalesced(
            &mut drag_state,
            &bridge,
            "m_Speed",
            json!(2.0),
            "Edit m_Speed",
            DragChange {
                changed: true,
                dragging: true,
                stopped: false,
            },
        );
        let begin_req = bridge.pop_native_command().expect("asset drag begin");
        assert_eq!(begin_req.command.kind_key(), "undo_begin_group");
        let preview_req = bridge.pop_native_command().expect("asset drag preview");
        assert!(matches!(
            preview_req.command,
            NativeGuiCommand::AssetPropertySet { save: false, .. }
        ));

        asset_target.commit_coalesced(
            &mut drag_state,
            &bridge,
            "m_Speed",
            json!(5.0),
            "Edit m_Speed",
            DragChange {
                changed: false,
                dragging: false,
                stopped: true,
            },
        );
        let commit_req = bridge
            .pop_native_command()
            .expect("asset drag release commit");
        assert!(matches!(
            &commit_req.command,
            NativeGuiCommand::AssetPropertySet { value, save: true, .. } if value == &json!(5.0)
        ));
        let end_req = bridge.pop_native_command().expect("asset drag end");
        assert_eq!(end_req.command.kind_key(), "undo_end_group");

        // Abandoned asset drag must still flush save=true before undo_end_group.
        asset_target.commit_coalesced(
            &mut drag_state,
            &bridge,
            "m_Speed",
            json!(7.5),
            "Edit m_Speed",
            DragChange {
                changed: true,
                dragging: true,
                stopped: false,
            },
        );
        while bridge.pop_native_command().is_some() {}
        finish_live_drag_if_pointer_up(&mut drag_state, false, &bridge);
        let flush_req = bridge
            .pop_native_command()
            .expect("abandoned asset save commit");
        assert!(matches!(
            &flush_req.command,
            NativeGuiCommand::AssetPropertySet { value, save: true, .. } if value == &json!(7.5)
        ));
        let abandon_end = bridge.pop_native_command().expect("abandoned asset end");
        assert_eq!(abandon_end.command.kind_key(), "undo_end_group");
    }

    #[test]
    fn compound_value_parsers_handle_arrays_and_objects() {
        assert_eq!(json_to_vec2(&json!([1.5, -2.25])), [1.5, -2.25]);
        assert_eq!(json_to_vec2(&json!({"x": 3.0, "y": 4.0})), [3.0, 4.0]);

        assert_eq!(json_to_ivec2(&json!([7, -9])), [7, -9]);
        assert_eq!(json_to_ivec2(&json!({"x": 1, "y": 2})), [1, 2]);

        assert_eq!(json_to_vec3(&json!([1.0, 2.0, 3.0])), [1.0, 2.0, 3.0]);
        assert_eq!(
            json_to_vec3(&json!({"x": -1.0, "y": 0.5, "z": 2.5})),
            [-1.0, 0.5, 2.5]
        );

        assert_eq!(json_to_ivec3(&json!([4, 5, 6])), [4, 5, 6]);
        assert_eq!(json_to_ivec3(&json!({"x": -1, "y": 0, "z": 2})), [-1, 0, 2]);

        assert_eq!(
            json_to_vec4(&json!([0.1, 0.2, 0.3, 0.4])),
            [0.1, 0.2, 0.3, 0.4]
        );
        assert_eq!(
            json_to_rgba(&json!([0.2, 0.4, 0.6, 0.8])),
            [0.2, 0.4, 0.6, 0.8]
        );
        assert_eq!(
            json_to_rgba(&json!({"r": 0.1, "g": 0.3, "b": 0.5, "a": 0.7})),
            [0.1, 0.3, 0.5, 0.7]
        );
    }

    #[test]
    fn reorder_target_index_handles_downward_and_upward_drags_without_off_by_one() {
        // List of 4 items [A, B, C, D]:
        // Dragging A (0) to slot 0 or slot 1 (above B) is a no-op -> target 0.
        assert_eq!(reorder_target_index(0, 0, 4), 0);
        assert_eq!(reorder_target_index(0, 1, 4), 0);
        // Dragging A (0) above C (slot 2) -> lands at index 1 (between B and C).
        assert_eq!(reorder_target_index(0, 2, 4), 1);
        // Dragging A (0) below D (slot 4) -> lands at index 3 (end).
        assert_eq!(reorder_target_index(0, 4, 4), 3);
        // Dragging D (3) above B (slot 1) -> lands at index 1.
        assert_eq!(reorder_target_index(3, 1, 4), 1);
        // Dragging D (3) to slot 3 or 4 -> no-op (index 3).
        assert_eq!(reorder_target_index(3, 3, 4), 3);
        assert_eq!(reorder_target_index(3, 4, 4), 3);
    }

    #[test]
    fn flags_enum_summary_handles_explicit_everything_minus_one() {
        let names: Vec<String> = ["Everything", "Nothing", "Alpha", "Beta", "Gamma"]
            .into_iter()
            .map(String::from)
            .collect();
        let values = [-1i64, 0, 1, 2, 4];

        assert_eq!(flags_enum_summary(0, &names, &values), "Nothing");
        assert_eq!(flags_enum_summary(-1, &names, &values), "Everything");
        // All individual positive bits set (1 | 2 | 4 = 7) must also report "Everything"
        // even when Everything = -1 is in the enum value list.
        assert_eq!(flags_enum_summary(7, &names, &values), "Everything");
        assert_eq!(flags_enum_summary(1, &names, &values), "Alpha");
        assert_eq!(flags_enum_summary(3, &names, &values), "Mixed...");
    }

    #[test]
    fn mixed_textarea_blur_without_edit_does_not_wipe_values() {
        let ctx = egui::Context::default();
        let theme = crate::theme::Theme::from_preset(crate::theme::ThemePreset::Noir);
        let bridge = EditorBridge::new(std::sync::Arc::default());
        let mut prop = SerializedProp {
            name: "bio".into(),
            property_path: "bio".into(),
            property_type: "String".into(),
            value: json!("Original"),
            has_multiple_different_values: true,
            text_area: Some((2, 6)),
            ..Default::default()
        };
        let mut picker = None;
        let mut live_drag = None;
        let target = PropTarget::Component {
            go_id: "go:1",
            comp_id: "comp:1",
            comp_type: "TestScript",
            extra_comp_ids: &[],
            is_prefab_instance: false,
        };

        // Frame 1: render mixed TextArea and focus it by clicking inside it.
        let mut text_rect = egui::Rect::NOTHING;
        let mut out = ctx.run_ui(egui::RawInput::default(), |ui| {
            ui.set_width(300.0);
            draw_serialized_prop(
                ui,
                &theme,
                &mut prop,
                target,
                None,
                &[],
                &mut picker,
                &mut live_drag,
                &bridge,
            );
            text_rect = ui.min_rect();
        });
        out.textures_delta.clear();

        let click_pos = text_rect.center();
        let mut click_in = egui::RawInput::default();
        click_in.events.push(egui::Event::PointerButton {
            pos: click_pos,
            button: egui::PointerButton::Primary,
            pressed: true,
            modifiers: egui::Modifiers::NONE,
        });
        click_in.events.push(egui::Event::PointerButton {
            pos: click_pos,
            button: egui::PointerButton::Primary,
            pressed: false,
            modifiers: egui::Modifiers::NONE,
        });
        let mut out = ctx.run_ui(click_in, |ui| {
            ui.set_width(300.0);
            draw_serialized_prop(
                ui,
                &theme,
                &mut prop,
                target,
                None,
                &[],
                &mut picker,
                &mut live_drag,
                &bridge,
            );
        });
        out.textures_delta.clear();

        // Frame 3: blur by clicking outside without typing anything.
        let outside = egui::pos2(text_rect.right() + 100.0, text_rect.bottom() + 100.0);
        let mut blur_in = egui::RawInput::default();
        blur_in.events.push(egui::Event::PointerButton {
            pos: outside,
            button: egui::PointerButton::Primary,
            pressed: true,
            modifiers: egui::Modifiers::NONE,
        });
        blur_in.events.push(egui::Event::PointerButton {
            pos: outside,
            button: egui::PointerButton::Primary,
            pressed: false,
            modifiers: egui::Modifiers::NONE,
        });
        let mut out = ctx.run_ui(blur_in, |ui| {
            ui.set_width(300.0);
            draw_serialized_prop(
                ui,
                &theme,
                &mut prop,
                target,
                None,
                &[],
                &mut picker,
                &mut live_drag,
                &bridge,
            );
        });
        out.textures_delta.clear();

        assert!(
            bridge.pop_native_command().is_none(),
            "blurring a mixed [TextArea] without editing must not emit a wipe command"
        );
    }

    #[test]
    fn read_only_boolean_prop_ignores_clicks() {
        let ctx = egui::Context::default();
        let theme = crate::theme::Theme::from_preset(crate::theme::ThemePreset::Noir);
        let bridge = EditorBridge::new(std::sync::Arc::default());
        let mut prop = SerializedProp {
            name: "lockedFlag".into(),
            property_path: "lockedFlag".into(),
            property_type: "Boolean".into(),
            value: json!(false),
            is_read_only: true,
            ..Default::default()
        };
        let mut picker = None;
        let mut live_drag = None;
        let target = PropTarget::Component {
            go_id: "go:1",
            comp_id: "comp:1",
            comp_type: "TestScript",
            extra_comp_ids: &[],
            is_prefab_instance: false,
        };

        let mut row_rect = egui::Rect::NOTHING;
        let mut out = ctx.run_ui(egui::RawInput::default(), |ui| {
            ui.set_width(300.0);
            draw_serialized_prop(
                ui,
                &theme,
                &mut prop,
                target,
                None,
                &[],
                &mut picker,
                &mut live_drag,
                &bridge,
            );
            row_rect = ui.min_rect();
        });
        out.textures_delta.clear();

        let click_pos = egui::pos2(row_rect.center().x + 20.0, row_rect.center().y);
        let mut click = egui::RawInput::default();
        click.events.push(egui::Event::PointerButton {
            pos: click_pos,
            button: egui::PointerButton::Primary,
            pressed: true,
            modifiers: egui::Modifiers::NONE,
        });
        click.events.push(egui::Event::PointerButton {
            pos: click_pos,
            button: egui::PointerButton::Primary,
            pressed: false,
            modifiers: egui::Modifiers::NONE,
        });
        let mut out = ctx.run_ui(click, |ui| {
            ui.set_width(300.0);
            draw_serialized_prop(
                ui,
                &theme,
                &mut prop,
                target,
                None,
                &[],
                &mut picker,
                &mut live_drag,
                &bridge,
            );
        });
        out.textures_delta.clear();

        assert_eq!(prop.value, json!(false));
        assert!(bridge.pop_native_command().is_none());
    }
}
