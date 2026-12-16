//! Animator controller authoring. The summary belongs to EditorState. Layout and
//! interaction stay local, with a single edit sent on release of a state drag.
use crate::{
    bridge::{EditorBridge, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    state::{AssetEntry, EditorState},
    theme::{BAR_HEIGHT, LABEL_FONT, Theme},
    widgets::{self, IconKind},
};
use egui::{
    Align, Align2, Color32, FontId, Id, Layout, Painter, PointerButton, Pos2, Rect, RichText,
    Sense, Stroke, Ui, Vec2, pos2, vec2,
};
use serde_json::{Value, json};
use std::collections::HashMap;

fn list<'a>(value: &'a Value, key: &str) -> &'a [Value] {
    value[key].as_array().map(Vec::as_slice).unwrap_or_default()
}

fn name(value: &Value) -> &str {
    value["name"].as_str().unwrap_or_default()
}

fn asset_is(asset: &AssetEntry, extension: &str) -> bool {
    !asset.is_folder
        && asset
            .path
            .rsplit_once('.')
            .is_some_and(|(_, ext)| ext.eq_ignore_ascii_case(extension))
}

fn file_name(path: &str) -> &str {
    path.rsplit('/').next().unwrap_or(path)
}

fn inspect(bridge: &EditorBridge, path: &str) {
    bridge.request_native(NativeGuiRequest::AnimatorControllerInspect { path: path.into() });
}

struct Editor<'a> {
    bridge: &'a EditorBridge,
    path: &'a str,
    layer: usize,
    writable: bool,
}

impl Editor<'_> {
    fn edit(&self, mut args: Value) {
        if !self.writable {
            return;
        }
        args["path"] = self.path.into();
        args["layer"] = self.layer.into();
        self.bridge.send_command(
            NativeGuiCommand::AnimatorControllerEdit {
                path: self.path.into(),
                patch: args,
            },
            "Edit Animator Controller",
            RefreshFlags::NONE,
        );
    }
}

const STATE_SIZE: Vec2 = vec2(166., 46.);
const SPECIAL_SIZE: Vec2 = vec2(112., 32.);

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Node {
    Any,
    Entry,
    Exit,
    State(usize),
}

impl Node {
    fn label(self, layer: &Value) -> &str {
        match self {
            Self::State(i) => name(&layer["states"][i]),
            Self::Any => "Any State",
            Self::Entry => "Entry",
            Self::Exit => "Exit",
        }
    }

    fn transitions(self, layer: &Value) -> &[Value] {
        match self {
            Self::State(i) => list(&layer["states"][i], "transitions"),
            Self::Any => list(layer, "anyStateTransitions"),
            Self::Entry => list(layer, "entryTransitions"),
            Self::Exit => &[],
        }
    }

    fn source(self, layer: &Value) -> Option<&str> {
        match self {
            Self::Any => Some("AnyState"),
            Self::Entry => Some("Entry"),
            Self::Exit => None,
            Self::State(_) => {
                let s = self.label(layer);
                // The command reserves both names, case-insensitively.
                (!s.eq_ignore_ascii_case("Entry") && !s.eq_ignore_ascii_case("AnyState"))
                    .then_some(s)
            }
        }
    }

    fn destination(self, layer: &Value, from: Node) -> Option<&str> {
        match self {
            Self::State(_) if !self.label(layer).eq_ignore_ascii_case("Exit") => {
                Some(self.label(layer))
            }
            Self::Exit if matches!(from, Self::State(_)) => Some("Exit"),
            _ => None,
        }
    }
}

fn position(state: &Value, index: usize) -> Pos2 {
    let p = &state["position"];
    let xy = |i: usize, field: &str| {
        p[i].as_f64()
            .or_else(|| p[field].as_f64())
            .map(|n| n as f32)
    };
    match (xy(0, "x"), xy(1, "y")) {
        (Some(x), Some(y)) if x.is_finite() && y.is_finite() => pos2(x, y),
        _ => pos2((index % 3) as f32 * 210., (index / 3) as f32 * 76.),
    }
}

#[derive(Clone)]
struct Graph {
    points: Vec<Pos2>,
    indices: HashMap<String, usize>,
    entry: Pos2,
    any: Pos2,
    exit: Pos2,
    bounds: Rect,
}

impl Default for Graph {
    fn default() -> Self {
        Self::new(&Value::Null)
    }
}

impl Graph {
    fn new(layer: &Value) -> Self {
        let states = list(layer, "states");
        let mut points = Vec::with_capacity(states.len());
        let mut indices = HashMap::with_capacity(states.len());
        let mut bounds = Rect::NOTHING;
        for (i, state) in states.iter().enumerate() {
            let p = position(state, i);
            points.push(p);
            bounds = bounds.union(Rect::from_min_size(p, STATE_SIZE));
            indices.insert(name(state).to_owned(), i);
        }
        if states.is_empty() {
            bounds = Rect::from_min_size(Pos2::ZERO, STATE_SIZE);
        }
        // Inspect provides state top-lefts but no positions for the three special nodes.
        let x = bounds.left() - 110.;
        let entry = pos2(x, bounds.top() + STATE_SIZE.y / 2.);
        let any = entry - vec2(0., 70.);
        let exit = pos2(bounds.right() + 110., bounds.bottom() - STATE_SIZE.y / 2.);
        for center in [entry, any, exit] {
            bounds = bounds.union(Rect::from_center_size(center, SPECIAL_SIZE));
        }
        Self {
            points,
            indices,
            entry,
            any,
            exit,
            bounds,
        }
    }

    fn matches(&self, layer: &Value) -> bool {
        let states = list(layer, "states");
        states.len() == self.points.len()
            && states.iter().enumerate().all(|(i, s)| {
                self.indices.get(name(s)) == Some(&i) && position(s, i) == self.points[i]
            })
    }

    fn nodes(&self) -> impl DoubleEndedIterator<Item = Node> {
        [Node::Any, Node::Entry, Node::Exit]
            .into_iter()
            .chain((0..self.points.len()).map(Node::State))
    }

    fn target(&self, tr: &Value) -> Option<Node> {
        if tr["isExit"] == true {
            Some(Node::Exit)
        } else {
            self.indices
                .get(tr["to"].as_str()?)
                .copied()
                .map(Node::State)
        }
    }

    fn rect(&self, node: Node) -> Rect {
        let center = match node {
            Node::Any => self.any,
            Node::Entry => self.entry,
            Node::Exit => self.exit,
            Node::State(i) => return Rect::from_min_size(self.points[i], STATE_SIZE),
        };
        Rect::from_center_size(center, SPECIAL_SIZE)
    }

    fn hit(&self, p: Pos2) -> Option<Node> {
        self.nodes().rev().find(|&n| self.rect(n).contains(p))
    }
}

#[derive(Clone, Copy)]
struct View {
    origin: Pos2,
    scale: f32,
}

impl View {
    fn fit(canvas: Rect, bounds: Rect) -> Self {
        let ratio = (canvas.size() - Vec2::splat(36.)) / bounds.size();
        let scale = ratio.x.min(ratio.y).clamp(0.01, 1.15);
        Self {
            origin: canvas.center() - bounds.center().to_vec2() * scale,
            scale,
        }
    }
    fn screen(self, p: Pos2) -> Pos2 {
        self.origin + p.to_vec2() * self.scale
    }
    fn world(self, p: Pos2) -> Pos2 {
        ((p - self.origin) / self.scale).to_pos2()
    }
    fn zoom(&mut self, p: Pos2, factor: f32) {
        let anchor = self.world(p);
        self.scale = (self.scale * factor).clamp(0.01, 3.);
        self.origin = p - anchor.to_vec2() * self.scale;
    }
}

#[derive(Clone, Copy)]
struct Drag {
    index: usize,
    start: Pos2,
}

#[derive(Clone, Default)]
struct Panel {
    path: String,
    graph: Graph,
    layer: usize,
    parameters: bool,
    sidebar: Option<bool>,
    fit: bool,
    drag: Option<Drag>,
    selected: Option<Node>,
    new_state: String,
    new_param: String,
    parameter_filter: String,
    param_type: usize,
    new_layer: String,
    transition: Transition,
}

impl Panel {
    fn select(&mut self, node: Option<Node>, layer: &Value, selected: &mut Option<String>) {
        self.selected = node;
        *selected = node
            .filter(|n| matches!(n, Node::State(_)))
            .map(|n| n.label(layer).to_owned());
        self.transition = Transition::default();
        if node.is_some() {
            self.parameters = false;
        }
    }

    fn set_layer(&mut self, i: usize, selected: &mut Option<String>) {
        self.layer = i;
        self.select(None, &Value::Null, selected);
        self.drag = None;
        self.fit = true;
    }
}

pub fn show_parameters(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = &state.theme;
    let path = &mut state.animator_controller_path;
    if path.is_empty()
        && let Some(a) = state.assets.iter().find(|a| asset_is(a, "controller"))
    {
        path.clone_from(&a.path);
    }
    let id = ui.make_persistent_id("parameter_editor");
    let mut panel = ui
        .ctx()
        .data_mut(|d| d.remove_temp::<Panel>(id))
        .unwrap_or_default();
    egui::Frame::NONE
        .inner_margin(egui::Margin::same(10))
        .show(ui, |ui| {
            ui.set_width(ui.available_width().min(540.));
            ui.horizontal(|ui| {
                let label = if path.is_empty() {
                    "No controller"
                } else {
                    file_name(path)
                };
                widgets::field_combo(ui, theme, "controller", label)
                    .width((ui.available_width() - 58.).max(70.))
                    .show_ui(ui, |ui| {
                        for asset in state.assets.iter().filter(|a| asset_is(a, "controller")) {
                            if ui
                                .selectable_label(*path == asset.path, file_name(&asset.path))
                                .on_hover_text(&asset.path)
                                .clicked()
                            {
                                path.clone_from(&asset.path);
                            }
                        }
                    });
                let reload =
                    widgets::small_action(ui, theme, IconKind::Refresh, "Reload controller", false)
                        .clicked();
                if !path.is_empty()
                    && (reload
                        || panel.path != *path && state.animator_controller_raw["path"] != *path)
                {
                    state.animator_controller_raw = Value::Null;
                    inspect(bridge, path);
                }
                if panel.path != *path {
                    panel = Panel {
                        path: path.clone(),
                        ..Default::default()
                    };
                }
                if widgets::small_action(
                    ui,
                    theme,
                    IconKind::Animator,
                    "Open Animator graph",
                    false,
                )
                .clicked()
                {
                    state
                        .pending_open_tabs
                        .push(crate::layout::EditorTab::Animator);
                }
            });
            if path.is_empty() {
                ui.label("No Animator Controller assets found");
                return;
            }
            if state.animator_controller_raw["path"] != *path {
                ui.label("Controller unavailable. Refresh to retry.");
                return;
            }
            let editor = Editor {
                bridge,
                path,
                layer: 0,
                writable: !state.status.is_playing,
            };
            if !editor.writable {
                ui.label("Read-only in Play mode");
            }
            ui.add_space(6.);
            egui::ScrollArea::vertical().show(ui, |ui| {
                panel.params(
                    ui,
                    theme,
                    list(&state.animator_controller_raw, "parameters"),
                    &editor,
                )
            });
        });
    ui.ctx().data_mut(|d| d.insert_temp(id, panel));
}

fn parameter_default(ui: &mut Ui, theme: &Theme, p: &Value, editor: &Editor<'_>) {
    let ty = p["type"].as_str().unwrap_or("?");
    let key = match ty {
        "Bool" => "defaultBool",
        "Int" => "defaultInt",
        "Float" => "defaultFloat",
        _ => {
            ui.colored_label(theme.text_3, ty);
            return;
        }
    };
    let mut next = None;
    ui.add_enabled_ui(editor.writable, |ui| {
        if ty == "Bool" {
            let mut value = p[key].as_bool().unwrap_or(false);
            widgets::property_row(ui, theme, ty, false, |ui| {
                if ui.checkbox(&mut value, "").changed() {
                    next = Some(json!(value));
                }
            });
        } else if let Some(raw) =
            super::super::project_settings::commit_text_row(ui, theme, key, ty, &p[key].to_string())
        {
            next = if ty == "Int" {
                raw.trim().parse::<i32>().ok().map(|v| json!(v))
            } else {
                raw.trim()
                    .parse::<f32>()
                    .ok()
                    .filter(|v| v.is_finite())
                    .map(|v| json!(v))
            };
        }
    });
    if let Some(v) = next {
        let mut args = p.clone();
        args["op"] = json!("add_parameter");
        args[key] = v;
        editor.edit(args);
    }
}
pub fn show_animator(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let id = Id::NULL.with("animator_panel");
    let mut panel = ui
        .ctx()
        .data_mut(|d| d.remove_temp::<Panel>(id))
        .unwrap_or_default();
    panel.show(ui, state, bridge);
    ui.ctx().data_mut(|d| d.insert_temp(id, panel));
}

impl Panel {
    fn show(&mut self, ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
        let theme = &state.theme;
        let path = &mut state.animator_controller_path;
        if path.is_empty()
            && let Some(asset) = state.assets.iter().find(|a| asset_is(a, "controller"))
        {
            path.clone_from(&asset.path);
        }
        let raw = &mut state.animator_controller_raw;
        let available = ui.available_rect_before_wrap();
        if available.height() <= BAR_HEIGHT || available.width() < 115. {
            return;
        }
        let mut sidebar = self.sidebar.unwrap_or(available.width() >= 460.);
        let header = Rect::from_min_size(available.min, vec2(available.width(), BAR_HEIGHT));
        ui.advance_cursor_after_rect(available);
        ui.painter().rect_filled(header, 0., theme.chrome);
        let mut toolbar = child(
            ui,
            header.shrink2(vec2(6., 4.)),
            Layout::left_to_right(Align::Center),
        );
        let ui_bar = &mut toolbar;
        ui_bar.spacing_mut().item_spacing.x = 4.;
        if widgets::small_action(
            ui_bar,
            theme,
            IconKind::Layers,
            "Show or hide layers and parameters",
            sidebar,
        )
        .clicked()
        {
            sidebar = !sidebar;
            self.sidebar = Some(sidebar);
        }
        let width = ui_bar.available_width();
        let zoom_label = width > 375.;
        egui::ComboBox::from_id_salt("controller")
            .width((width - if zoom_label { 133. } else { 82. }).clamp(40., 300.))
            .icon(widgets::combo_arrow)
            .truncate()
            .selected_text(if path.is_empty() {
                "No controller"
            } else {
                file_name(path)
            })
            .show_ui(ui_bar, |ui| {
                for asset in state.assets.iter().filter(|a| asset_is(a, "controller")) {
                    if ui
                        .selectable_label(*path == asset.path, file_name(&asset.path))
                        .on_hover_text(&asset.path)
                        .clicked()
                    {
                        path.clone_from(&asset.path);
                    }
                }
            })
            .response
            .on_hover_text(path.as_str());
        let reload =
            widgets::small_action(ui_bar, theme, IconKind::Refresh, "Reload controller", false)
                .clicked();
        ui_bar.with_layout(Layout::right_to_left(Align::Center), |ui| {
            if widgets::toolbar_text_btn(ui, theme, false, "Fit", "Frame all states").clicked() {
                self.fit = true;
            }
            if zoom_label {
                let (r, _) = ui.allocate_exact_size(vec2(42., 22.), Sense::hover());
                ui.painter().text(
                    r.center(),
                    Align2::CENTER_CENTER,
                    format!("{:.0}%", state.animator_zoom * 100.),
                    FontId::monospace(11.5),
                    theme.text_3,
                );
            }
        });

        let body = Rect::from_min_max(header.left_bottom(), available.max);
        let changed = self.path != *path;
        if changed {
            *self = Self {
                path: path.clone(),
                sidebar: self.sidebar,
                fit: true,
                ..Default::default()
            };
            state.animator_selected_state = None;
        }
        if !path.is_empty() && (reload || (changed && raw["path"] != *path)) {
            *raw = Value::Null;
            inspect(bridge, path);
        }
        if path.is_empty() || raw["path"] != *path || !raw["layers"].is_array() {
            let msg = if path.is_empty() {
                "No Animator Controller assets found"
            } else if let Some((error, _)) = &state.status_toast
                && error.starts_with("animator_controller_inspect:")
            {
                error
            } else {
                "No controller data yet. Use Reload to retry."
            };
            child(ui, body.shrink(10.), Layout::top_down(Align::Center))
                .label(RichText::new(msg).color(theme.text_2));
            return;
        }
        let layers = list(&state.animator_controller_raw, "layers");
        if self.layer >= layers.len() {
            self.set_layer(0, &mut state.animator_selected_state);
        }
        let side_width = (body.width() * 0.29).clamp(214., 264.).min(body.width());
        let split_inspector = sidebar && body.width() >= 1120.;
        let mut canvas = body;
        let mut next_layer = self.layer;
        if sidebar {
            let side = Rect::from_min_size(body.min, vec2(side_width, body.height()));
            canvas.min.x = side.right();
            ui.painter().rect_filled(side, 0., theme.panel);
            let mut sidebar_ui =
                child(ui, side.shrink2(vec2(8., 6.)), Layout::top_down(Align::Min));
            self.sidebar(
                &mut sidebar_ui,
                state,
                bridge,
                &mut next_layer,
                split_inspector,
            );
            ui.painter()
                .vline(side.right(), side.y_range(), Stroke::new(1., theme.border));
        }
        if next_layer != self.layer {
            self.set_layer(next_layer, &mut state.animator_selected_state);
        }
        if canvas.width() < 30. || canvas.height() < 30. {
            return;
        }
        let Some(layer) = layers.get(self.layer) else {
            return;
        };
        let editor = Editor {
            bridge,
            path: &state.animator_controller_path,
            layer: self.layer,
            writable: !state.status.is_playing,
        };
        if !self.graph.matches(layer) {
            self.transition = Transition::default();
            self.graph = Graph::new(layer);
            self.transition = Transition::default();
            self.drag = None;
            if matches!(self.selected, Some(Node::State(_))) {
                self.selected = state
                    .animator_selected_state
                    .as_ref()
                    .and_then(|n| self.graph.indices.get(n))
                    .copied()
                    .map(Node::State);
                if self.selected.is_none() {
                    state.animator_selected_state = None;
                }
            }
        }
        if split_inspector {
            let side = body.with_min_x(body.right() - 296.);
            canvas.max.x = side.left();
            ui.painter().rect_filled(side, 0, theme.panel_alt);
            ui.painter()
                .vline(side.left(), side.y_range(), Stroke::new(1., theme.border));
            let mut details = child(
                ui,
                side.shrink2(vec2(10., 8.)),
                Layout::top_down(Align::Min),
            );
            super::section_heading(&mut details, theme, "Inspector");
            egui::ScrollArea::vertical()
                .id_salt(("animator_inspector", self.layer))
                .show(&mut details, |ui| {
                    self.state_details(ui, state, &editor, layer);
                });
        }
        self.canvas(
            ui,
            canvas,
            theme,
            layer,
            &editor,
            (
                &mut state.animator_pan,
                &mut state.animator_zoom,
                &mut state.animator_selected_state,
            ),
        );
    }
}

fn child(ui: &mut Ui, rect: Rect, layout: Layout) -> Ui {
    let mut child = ui.new_child(egui::UiBuilder::new().max_rect(rect).layout(layout));
    child.shrink_clip_rect(rect);
    child
}

impl Panel {
    fn canvas(
        &mut self,
        ui: &mut Ui,
        area: Rect,
        theme: &Theme,
        layer: &Value,
        editor: &Editor<'_>,
        (pan, zoom, selected): (&mut Vec2, &mut f32, &mut Option<String>),
    ) {
        let response = ui.interact(
            area,
            ui.scope_id().with("animator_canvas"),
            Sense::click_and_drag(),
        );
        let mut view = if self.fit {
            View::fit(area, self.graph.bounds)
        } else {
            View {
                origin: area.center() + *pan,
                scale: *zoom,
            }
        };
        if response.hovered()
            && self.drag.is_none()
            && let Some(p) = response.hover_pos()
        {
            let factor = ui.input(|i| (i.smooth_scroll_delta.y * 0.0025).exp() * i.zoom_delta());
            if factor != 1. {
                self.fit = false;
                view.zoom(p, factor);
            }
        }
        if response.clicked() {
            let node = response
                .interact_pointer_pos()
                .and_then(|p| self.graph.hit(view.world(p)));
            self.select(node, layer, selected);
            if node.is_some() {
                self.sidebar = Some(true);
            }
        }
        if response.drag_started_by(PointerButton::Primary)
            && editor.writable
            && let Some(start) = ui.input(|i| i.pointer.press_origin())
            && let Some(Node::State(index)) = self.graph.hit(view.world(start))
        {
            self.select(Some(Node::State(index)), layer, selected);
            self.drag = Some(Drag { index, start });
            self.fit = false;
        }
        if ui.input(|i| i.key_pressed(egui::Key::Escape)) || !editor.writable {
            self.drag = None;
        }
        let mut offset = Vec2::ZERO;
        if let Some(drag) = self.drag {
            if let Some(p) = response.interact_pointer_pos() {
                offset = (p - drag.start) / view.scale;
                if response.drag_stopped_by(PointerButton::Primary) && offset != Vec2::ZERO {
                    let state = &layer["states"][drag.index];
                    let point = self.graph.points[drag.index] + offset;
                    let pos = &state["position"];
                    let z = pos[2]
                        .as_f64()
                        .or_else(|| pos["z"].as_f64())
                        .unwrap_or_default();
                    editor.edit(json!({"op":"edit_state","name":name(state),"position":[point.x,point.y,z]}));
                }
            }
        } else if response.dragged() {
            view.origin += response.drag_delta();
            self.fit = false;
        }
        *pan = view.origin - area.center();
        *zoom = view.scale;
        let painter = ui.painter().with_clip_rect(area);
        painter.rect_filled(area, 0., theme.bg);
        grid(&painter, area, view, theme);
        let rect = |n| {
            let mut r = self.graph.rect(n);
            if self.drag.is_some_and(|d| n == Node::State(d.index)) {
                r = r.translate(offset);
            }
            Rect::from_min_size(view.screen(r.min), r.size() * view.scale)
        };
        let default = layer["defaultState"]
            .as_str()
            .and_then(|s| self.graph.indices.get(s))
            .copied()
            .map(Node::State);
        if let Some(dst) = default {
            arrow(&painter, rect(Node::Entry), rect(dst), theme.sem_warn, 0.);
        }
        for source in self.graph.nodes() {
            for tr in source.transitions(layer) {
                if let Some(target) = self.graph.target(tr) {
                    let col = if self.selected == Some(source) {
                        theme.sem_prefab
                    } else if tr["mute"] == true {
                        theme.border_strong
                    } else {
                        theme.text_3
                    };
                    arrow(
                        &painter,
                        rect(source),
                        rect(target),
                        col,
                        (6. * view.scale).clamp(3., 9.),
                    );
                }
            }
        }
        let hover = response
            .hover_pos()
            .and_then(|p| self.graph.hit(view.world(p)));
        for node in self.graph.nodes() {
            let r = rect(node);
            if !r.intersects(area) {
                continue;
            }
            let fill = match node {
                Node::Any => Color32::from_rgb(18, 112, 139),
                Node::Entry => Color32::from_rgb(24, 122, 81),
                Node::Exit => Color32::from_rgb(165, 57, 66),
                Node::State(_) if self.selected == Some(node) => theme.selected,
                Node::State(_) if default == Some(node) => {
                    theme.panel.lerp_to_gamma(theme.sem_warn, 0.34)
                }
                Node::State(_) => theme.elevated,
            };
            let stroke = if self.selected == Some(node) {
                Stroke::new(2., theme.sem_prefab)
            } else if hover == Some(node) {
                Stroke::new(1., theme.text_2)
            } else {
                Stroke::new(1., theme.border_strong)
            };
            painter.rect(
                r,
                theme.small_radius(),
                fill,
                stroke,
                egui::StrokeKind::Inside,
            );
            if view.scale < 0.32 {
                continue;
            }
            let text = painter.with_clip_rect(r.shrink(2.));
            let font = (LABEL_FONT * view.scale).clamp(10., 20.);
            if let Node::State(i) = node {
                let (fg, sub) = (theme.text, theme.text_2);
                let motion = layer["states"][i]["motionName"]
                    .as_str()
                    .filter(|s| !s.is_empty())
                    .unwrap_or("No Motion");
                let split = r.height() >= font * 2.65 && r.width() >= 84.;
                text.text(
                    r.center() - vec2(0., if split { r.height() * 0.18 } else { 0. }),
                    Align2::CENTER_CENTER,
                    node.label(layer),
                    FontId::proportional(font),
                    fg,
                );
                if split {
                    text.text(
                        r.center() + vec2(0., r.height() * 0.21),
                        Align2::CENTER_CENTER,
                        motion,
                        FontId::proportional(font * 0.84),
                        sub,
                    );
                }
            } else {
                text.text(
                    r.center(),
                    Align2::CENTER_CENTER,
                    node.label(layer),
                    FontId::proportional(font),
                    Color32::WHITE,
                );
            }
        }
        if let Some(node) = hover {
            response.on_hover_text(node.label(layer));
        }
        if !ui.input(|i| i.pointer.primary_down()) {
            self.drag = None;
        }
    }
}

fn grid(painter: &Painter, area: Rect, view: View, theme: &Theme) {
    let mut step = 24. * view.scale;
    while step < 12. {
        step *= 5.;
    }
    for (spacing, color) in [
        (step, theme.border_subtle.gamma_multiply(0.58)),
        (step * 5., theme.border.gamma_multiply(0.8)),
    ] {
        let stroke = Stroke::new(1., color);
        let mut x = area.left() + (view.origin.x - area.left()).rem_euclid(spacing);
        while x < area.right() {
            painter.vline(x, area.y_range(), stroke);
            x += spacing;
        }
        let mut y = area.top() + (view.origin.y - area.top()).rem_euclid(spacing);
        while y < area.bottom() {
            painter.hline(area.x_range(), y, stroke);
            y += spacing;
        }
    }
}

fn arrow(painter: &Painter, from: Rect, to: Rect, color: Color32, lane: f32) {
    if !from.union(to).expand(20.).intersects(painter.clip_rect()) {
        return;
    }
    let stroke = Stroke::new(1.5, color);
    let (start, end) = if from == to {
        let a = from.center_top() - vec2(12., 0.);
        let b = from.center_top() + vec2(12., 0.);
        let up = vec2(0., 16.);
        painter.line_segment([a, a - up], stroke);
        painter.line_segment([b - up, b], stroke);
        (a - up, b - up)
    } else {
        if to.center() == from.center() {
            return;
        }
        let direction = (to.center() - from.center()).normalized();
        // Offset both endpoints to separate opposing transitions. Place the arrowhead
        // in the visible gap even for a small special node and a wide state.
        let shift = vec2(-direction.y, direction.x) * lane;
        let edge = |r: Rect, d: Vec2| {
            let half = r.size() * 0.5;
            let tx = (half.x - shift.x * d.x.signum()) / d.x.abs();
            let ty = (half.y - shift.y * d.y.signum()) / d.y.abs();
            r.center() + shift + d * tx.min(ty)
        };
        (edge(from, direction), edge(to, -direction))
    };
    let delta = end - start;
    if delta.length() < 1. {
        return;
    }
    let middle = start + delta * 0.5;
    let d = delta.normalized() * (delta.length() * 0.4).min(5.);
    let side = vec2(-d.y, d.x) * 0.78;
    painter.line_segment([start, end], stroke);
    for tip in [middle - d + side, middle - d - side] {
        painter.line_segment([tip, middle + d], Stroke::new(2., color));
    }
}

fn add_named(
    ui: &mut Ui,
    label: &str,
    draft: &mut String,
    existing: &[Value],
    submit: impl FnOnce(&str),
) {
    let button = ui.button(label);
    egui::Popup::menu(&button)
        .close_behavior(egui::PopupCloseBehavior::CloseOnClickOutside)
        .show(|ui| {
            ui.set_width(190.);
            let field = ui.add(
                egui::TextEdit::singleline(draft)
                    .hint_text("Name")
                    .desired_width(f32::INFINITY),
            );
            let value = draft.trim();
            let duplicate = existing.iter().any(|s| name(s) == value);
            if duplicate {
                ui.label("Name already in use");
            }
            let valid = !value.is_empty() && !duplicate;
            if ui.add_enabled(valid, egui::Button::new("Create")).clicked()
                || (valid && field.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter)))
            {
                submit(value);
                draft.clear();
                ui.close();
            }
        });
}

fn remove(ui: &mut Ui, theme: &Theme, what: &str) -> bool {
    let button = widgets::small_action(ui, theme, IconKind::Close, "Remove", false);
    egui::Popup::menu(&button)
        .show(|ui| {
            ui.set_max_width(240.);
            ui.label(format!("Remove {what}?"));
            if ui
                .button(RichText::new("Remove").color(theme.sem_err))
                .clicked()
            {
                ui.close();
                return true;
            }
            false
        })
        .is_some_and(|r| r.inner)
}

impl Panel {
    fn sidebar(
        &mut self,
        ui: &mut Ui,
        state: &EditorState,
        bridge: &EditorBridge,
        next_layer: &mut usize,
        split_inspector: bool,
    ) {
        let theme = &state.theme;
        let raw = &state.animator_controller_raw;
        let params = list(raw, "parameters");
        let editor = Editor {
            bridge,
            path: &state.animator_controller_path,
            layer: self.layer,
            writable: !state.status.is_playing,
        };
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 2.;
            if widgets::toolbar_text_btn(ui, theme, !self.parameters, "Layers", "Controller layers")
                .clicked()
            {
                self.parameters = false;
            }
            if widgets::toolbar_text_btn(
                ui,
                theme,
                self.parameters,
                "Parameters",
                "Controller parameters",
            )
            .clicked()
            {
                self.parameters = true;
            }
        });
        ui.separator();
        if !editor.writable {
            ui.label(RichText::new("Read-only in Play mode").color(theme.text_3));
        }
        if let Some((msg, _)) = &state.status_toast
            && let Some(error) = msg.strip_prefix("animator_controller_edit: ")
        {
            ui.add(egui::Label::new(RichText::new(error).color(theme.sem_err)).truncate())
                .on_hover_text(error);
        }
        egui::ScrollArea::vertical()
            .id_salt(("controller_sidebar", self.parameters, self.layer))
            .auto_shrink([false, false])
            .show(ui, |ui| {
                if self.parameters {
                    self.params(ui, theme, params, &editor);
                } else {
                    self.layers(ui, state, &editor, next_layer);
                    if !split_inspector && let Some(layer) = list(raw, "layers").get(self.layer) {
                        ui.separator();
                        self.state_details(ui, state, &editor, layer);
                    }
                }
            });
    }

    fn layers(
        &mut self,
        ui: &mut Ui,
        state: &EditorState,
        editor: &Editor<'_>,
        next_layer: &mut usize,
    ) {
        let theme = &state.theme;
        let layers = list(&state.animator_controller_raw, "layers");
        for (i, l) in layers.iter().enumerate() {
            let (r, response) =
                ui.allocate_exact_size(vec2(ui.available_width(), 29.), Sense::click());
            if response.clicked() {
                *next_layer = i;
            }
            let fill = if self.layer == i {
                theme.selected_strong
            } else if response.hovered() {
                theme.hover
            } else {
                theme.panel_alt
            };
            ui.painter().rect_filled(r, theme.small_radius(), fill);
            widgets::paint_icon(
                ui.painter(),
                Rect::from_center_size(r.left_center() + vec2(15., 0.), vec2(15., 15.)),
                IconKind::Layers,
                theme.text_2,
            );
            let text = Rect::from_min_max(r.min + vec2(29., 0.), r.max - vec2(45., 0.));
            ui.painter().with_clip_rect(text).text(
                text.left_center(),
                Align2::LEFT_CENTER,
                name(l),
                FontId::proportional(LABEL_FONT),
                theme.text,
            );
            if let Some(w) = l["defaultWeight"].as_f64() {
                ui.painter().text(
                    r.right_center() - vec2(8., 0.),
                    Align2::RIGHT_CENTER,
                    format!("{w:.2}"),
                    FontId::monospace(11.),
                    theme.text_2,
                );
            }
            response.on_hover_text(name(l));
        }
        let layer = layers.get(self.layer);
        ui.add_enabled_ui(editor.writable, |ui| {
            ui.horizontal(|ui| {
                add_named(ui, "+ Layer", &mut self.new_layer, layers, |s| {
                    editor.edit(json!({"op":"add_layer","name":s}))
                });
                if let Some(l) = layer {
                    add_named(ui, "+ State", &mut self.new_state, list(l, "states"), |s| {
                        editor.edit(json!({"op":"add_state","name":s}))
                    });
                    if layers.len() > 1 && remove(ui, theme, name(l)) {
                        editor.edit(json!({"op":"remove_layer"}));
                    }
                }
            });
        });
    }

    fn state_details(
        &mut self,
        ui: &mut Ui,
        state: &EditorState,
        editor: &Editor<'_>,
        layer: &Value,
    ) {
        let theme = &state.theme;
        let Some(node) = self.selected else {
            ui.label(
                RichText::new("Select a state to inspect its motion and transitions.")
                    .color(theme.text_3)
                    .size(12.),
            );
            return;
        };
        if let Node::State(i) = node
            && state.animator_selected_state.as_deref() != Some(name(&layer["states"][i]))
        {
            return;
        }
        let title = node.label(layer);
        ui.add(egui::Label::new(RichText::new(title).strong()).wrap());
        ui.add_enabled_ui(editor.writable, |ui| {
            if let Node::State(i) = node {
                Self::properties(ui, state, editor, layer, i);
            }
            self.transitions(ui, state, editor, layer, node);
        });
    }

    fn properties(ui: &mut Ui, state: &EditorState, editor: &Editor<'_>, layer: &Value, i: usize) {
        let theme = &state.theme;
        let st = &layer["states"][i];
        let title = name(st);
        ui.horizontal(|ui| {
            if layer["defaultState"] == title {
                ui.label(RichText::new("Default State").color(theme.sem_warn));
            } else if ui.button("Set Default").clicked() {
                editor.edit(json!({"op":"set_default_state","name":title}));
            }
            if remove(ui, theme, title) {
                editor.edit(json!({"op":"remove_state","name":title}));
            }
        });
        ui.label(RichText::new("Motion").color(theme.text_3).size(12.));
        let motion = st["motionPath"].as_str();
        egui::ComboBox::from_id_salt("state_motion")
            .width(ui.available_width())
            .icon(widgets::combo_arrow)
            .truncate()
            .selected_text(
                st["motionName"]
                    .as_str()
                    .or_else(|| motion.map(file_name))
                    .unwrap_or("None"),
            )
            .show_ui(ui, |ui| {
                if ui.selectable_label(motion.is_none(), "None").clicked() {
                    editor.edit(json!({"op":"edit_state","name":title,"motionPath":null}));
                }
                for a in state.assets.iter().filter(|a| asset_is(a, "anim")) {
                    if ui
                        .selectable_label(motion == Some(a.path.as_str()), file_name(&a.path))
                        .on_hover_text(&a.path)
                        .clicked()
                    {
                        editor.edit(json!({"op":"edit_state","name":title,"motionPath":a.path}));
                    }
                }
            })
            .response
            .on_hover_text(motion.unwrap_or("No motion asset path"));
        let speed = st["speed"].as_f64().unwrap_or(1.);
        ui.horizontal(|ui| {
            ui.label("Speed");
            ui.monospace(format!("{speed:.3}"));
        });
    }

    fn transitions(
        &mut self,
        ui: &mut Ui,
        state: &EditorState,
        editor: &Editor<'_>,
        layer: &Value,
        node: Node,
    ) {
        let theme = &state.theme;
        let params = list(&state.animator_controller_raw, "parameters");
        if node == Node::Exit {
            return;
        }
        ui.add_space(4.);
        ui.separator();
        ui.label(RichText::new("Transitions").strong());
        let source = node.source(layer);
        for (index, tr) in node.transitions(layer).iter().enumerate() {
            ui.push_id(index, |ui| {
                ui.horizontal(|ui| {
                    if let Some(from) = source
                        && remove(ui, theme, "this transition")
                    {
                        editor.edit(json!({"op":"remove_transition","from":from,"index":index}));
                    }
                    let target = if tr["isExit"] == true {
                        "Exit"
                    } else {
                        tr["to"].as_str().unwrap_or_default()
                    };
                    let label = if target.is_empty() {
                        "Missing destination"
                    } else {
                        target
                    };
                    ui.add(egui::Label::new(label).truncate())
                        .on_hover_text(label);
                });
                for c in list(tr, "conditions") {
                    let param = c["parameter"].as_str().unwrap_or("?");
                    let mode = c["mode"].as_str().unwrap_or("?");
                    let text = match mode {
                        "If" | "IfNot" => format!("{param}  {mode}"),
                        _ => format!("{param}  {mode}  {}", c["threshold"]),
                    };
                    ui.label(RichText::new(text).size(11.5).color(theme.text_2));
                }
                if tr["hasExitTime"] == true {
                    ui.small(format!("Exit time  {}", tr["exitTime"]));
                }
            });
        }
        if let Some(from) = source {
            self.transition.show(ui, layer, node, from, params, editor);
        } else {
            ui.label("Reserved transition source name");
        }
    }

    fn params(&mut self, ui: &mut Ui, theme: &Theme, params: &[Value], editor: &Editor<'_>) {
        widgets::search_field(ui, theme, &mut self.parameter_filter, "Find parameters");
        let query = self.parameter_filter.trim().to_ascii_lowercase();
        ui.add_space(3.);
        for p in params {
            if !query.is_empty() && !name(p).to_ascii_lowercase().contains(&query) {
                continue;
            }
            ui.push_id(name(p), |ui| {
                ui.horizontal(|ui| {
                    if editor.writable && remove(ui, theme, name(p)) {
                        editor.edit(json!({"op":"remove_parameter","name":name(p)}));
                    }
                    ui.add(egui::Label::new(name(p)).truncate())
                        .on_hover_text(name(p));
                });
                parameter_default(ui, theme, p, editor);
            });
            ui.separator();
        }
        ui.add_enabled_ui(editor.writable, |ui| {
            ui.add(
                widgets::field_edit(&mut self.new_param)
                    .hint_text("Parameter name")
                    .desired_width(f32::INFINITY),
            );
            let duplicate = params.iter().any(|p| name(p) == self.new_param.trim());
            if duplicate {
                ui.label("Name already in use");
            }
            ui.horizontal(|ui| {
                let param = self.new_param.trim();
                let types = ["Float", "Int", "Bool", "Trigger"];
                egui::ComboBox::from_id_salt("parameter_type")
                    .width(88.)
                    .icon(widgets::combo_arrow)
                    .show_index(ui, &mut self.param_type, types.len(), |i| types[i]);
                if ui
                    .add_enabled(
                        !duplicate && !param.is_empty(),
                        widgets::action_button(theme, "+ Add"),
                    )
                    .clicked()
                {
                    editor.edit(
                        json!({"op":"add_parameter","name":param,"type":types[self.param_type]}),
                    );
                    self.new_param.clear();
                }
            });
        });
    }
}

#[derive(Clone, Default)]
struct Transition {
    open: bool,
    to: Option<Node>,
    param: Option<String>,
    mode: usize,
    threshold: f32,
}

impl Transition {
    fn show(
        &mut self,
        ui: &mut Ui,
        layer: &Value,
        node: Node,
        from: &str,
        params: &[Value],
        editor: &Editor<'_>,
    ) {
        if ui.selectable_label(self.open, "+ Transition").clicked() {
            self.open = !self.open;
        }
        if self.open {
            let states = list(layer, "states");
            if let Some(Node::State(i)) = self.to
                && i >= states.len()
            {
                self.to = None;
            }
            egui::ComboBox::from_id_salt("destination")
                .width(ui.available_width())
                .truncate()
                .selected_text(self.to.map(|n| n.label(layer)).unwrap_or("Destination"))
                .show_ui(ui, |ui| {
                    for dst in (0..states.len()).map(Node::State).chain([Node::Exit]) {
                        if let Some(label) = dst.destination(layer, node) {
                            ui.selectable_value(&mut self.to, Some(dst), label);
                        }
                    }
                });
            let param = self
                .param
                .as_deref()
                .and_then(|selected| params.iter().find(|p| name(p) == selected));
            egui::ComboBox::from_id_salt("condition")
                .width(ui.available_width())
                .truncate()
                .selected_text(param.map(name).unwrap_or("No condition"))
                .show_ui(ui, |ui| {
                    ui.selectable_value(&mut self.param, None, "No condition");
                    for p in params {
                        ui.selectable_value(&mut self.param, Some(name(p).to_owned()), name(p));
                    }
                });
            let param = self
                .param
                .as_deref()
                .and_then(|selected| params.iter().find(|p| name(p) == selected));
            let modes: &[&str] = match param.and_then(|p| p["type"].as_str()) {
                Some("Int") => &["Greater", "Less", "Equals", "NotEqual"],
                Some("Float") => &["Greater", "Less"],
                Some("Bool") => &["If", "IfNot"],
                _ => &["If"],
            };
            self.mode = self.mode.min(modes.len() - 1);
            if let Some(p) = param {
                ui.horizontal(|ui| {
                    egui::ComboBox::from_id_salt("mode").width(100.).show_index(
                        ui,
                        &mut self.mode,
                        modes.len(),
                        |i| modes[i],
                    );
                    if p["type"] == "Float" || p["type"] == "Int" {
                        ui.add(egui::DragValue::new(&mut self.threshold).speed(0.1));
                    }
                });
            }
            let to = self.to.and_then(|dst| dst.destination(layer, node));
            if node == Node::Any && param.is_none() {
                ui.small("Choose a condition for Any State.");
            }
            let missing = self.param.is_some() && param.is_none();
            if missing {
                ui.small("Parameter removed. Choose a condition again.");
            }
            let valid = !missing && to.is_some() && (param.is_some() || node != Node::Any);
            if ui.add_enabled(valid, egui::Button::new("Create")).clicked() {
                let mut args = json!({"op":"add_transition","from":from,"to":to});
                if let Some(p) = param {
                    args["conditions"] = json!([{"parameter":name(p),"mode":modes[self.mode],"threshold":self.threshold}]);
                }
                editor.edit(args);
                *self = Self::default();
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use egui::{Context, Event, FullOutput, RawInput};

    fn layer() -> Value {
        json!({"name":"Main","defaultState":"Idle","states":[
            {"name":"Idle","position":[0,0,7],"transitions":[{"to":"Run","isExit":false}]},
            {"name":"Run","position":[236,80,0],"transitions":[{"to":"Exit","isExit":true}]}
        ],"entryTransitions":[{"to":"Run"}],"anyStateTransitions":[{"to":"Idle"}]})
    }

    #[test]
    fn named_states_and_special_nodes_have_distinct_endpoints() {
        let mut l = layer();
        l["states"]
            .as_array_mut()
            .unwrap()
            .push(json!({"name":"Exit","position":[-123,210,0]}));
        let g = Graph::new(&l);
        assert_eq!(g.points[0], Pos2::ZERO);
        assert_eq!(
            g.target(&Node::Any.transitions(&l)[0]),
            Some(Node::State(0))
        );
        assert_eq!(
            g.target(&Node::Entry.transitions(&l)[0]),
            Some(Node::State(1))
        );
        assert_eq!(
            g.target(&Node::State(1).transitions(&l)[0]),
            Some(Node::Exit)
        );
        assert_eq!(
            g.target(&json!({"to":"Exit","isExit":false})),
            Some(Node::State(2))
        );
        assert_eq!(Node::Any.source(&l), Some("AnyState"));
        assert_eq!(Node::Exit.destination(&l, Node::Any), None);
        assert_eq!(Node::State(2).destination(&l, Node::State(0)), None);
        assert_eq!(Node::Exit.destination(&l, Node::State(0)), Some("Exit"));
    }

    #[test]
    fn fit_and_cursor_zoom_preserve_world_positions() {
        let g = Graph::new(
            &json!({"states":[{"name":"A","position":[-1000,218,0]},{"name":"B","position":[1240,1280,0]}]}),
        );
        let canvas = Rect::from_min_size(pos2(200., 30.), vec2(450., 300.));
        let mut v = View::fit(canvas, g.bounds);
        for n in g.nodes() {
            let r = g.rect(n);
            assert!(canvas.contains(v.screen(r.min)) && canvas.contains(v.screen(r.max)));
            assert_eq!(g.hit(v.world(v.screen(r.center()))), Some(n));
        }
        let cursor = pos2(243., 102.);
        let at = v.world(cursor);
        for factor in [1.3, 0.75, 50., 0.001] {
            v.zoom(cursor, factor);
            assert!(v.screen(at).distance(cursor) < 0.001);
        }
    }

    fn frame(
        ctx: &Context,
        state: &mut EditorState,
        bridge: &EditorBridge,
        events: Vec<Event>,
    ) -> FullOutput {
        let mut out = ctx.run_ui(
            RawInput {
                screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(890., 480.))),
                events,
                ..Default::default()
            },
            |ui| show_animator(ui, state, bridge),
        );
        out.textures_delta.clear();
        out
    }

    fn label(output: &FullOutput, text: &str) -> Pos2 {
        output
            .shapes
            .iter()
            .rev()
            .find_map(|shape| match &shape.shape {
                egui::Shape::Text(t) if t.galley.text() == text => {
                    let center = t.pos + t.galley.size() * 0.5;
                    assert!(shape.clip_rect.contains(center), "clipped {text}");
                    Some(center)
                }
                _ => None,
            })
            .unwrap_or_else(|| panic!("missing {text}"))
    }

    fn button(pos: Pos2, pressed: bool) -> Vec<Event> {
        vec![
            Event::PointerMoved(pos),
            Event::PointerButton {
                pos,
                button: PointerButton::Primary,
                pressed,
                modifiers: Default::default(),
            },
        ]
    }

    #[test]
    fn graph_and_sidebar_route_distinct_interactions_and_commit_one_drag() {
        let ctx = Context::default();
        let mut state = EditorState::new(Default::default());
        state.theme.apply_to_egui(&ctx);
        let bridge = EditorBridge::new(Default::default());
        state.animator_controller_path = "Assets/Move.controller".into();
        state.animator_controller_raw = json!({"path":state.animator_controller_path,"layers":[layer(),{"name":"Overlay","states":[]}],"parameters":[]});
        frame(&ctx, &mut state, &bridge, vec![]);
        let out = frame(&ctx, &mut state, &bridge, vec![]);
        let run = label(&out, "Run");
        let idle = label(&out, "Idle");
        let overlay = label(&out, "Overlay");
        assert!(overlay.x < label(&out, "Entry").x && idle.x < run.x);
        for down in [true, false] {
            frame(&ctx, &mut state, &bridge, button(run, down));
        }
        assert_eq!(state.animator_selected_state.as_deref(), Some("Run"));
        let out = frame(&ctx, &mut state, &bridge, vec![]);
        let set = label(&out, "Set Default");
        for down in [true, false] {
            frame(&ctx, &mut state, &bridge, button(set, down));
        }
        let NativeGuiCommand::AnimatorControllerEdit { patch, .. } =
            bridge.pop_native_command().unwrap().command
        else {
            panic!("expected AnimatorControllerEdit");
        };
        assert_eq!(
            patch,
            json!({"path":state.animator_controller_path,"layer":0,"op":"set_default_state","name":"Run"})
        );
        let zoom = state.animator_zoom;
        frame(&ctx, &mut state, &bridge, button(idle, true));
        let finish = idle + vec2(60., 30.);
        frame(&ctx, &mut state, &bridge, vec![Event::PointerMoved(finish)]);
        assert!(bridge.pop_native_command().is_none());
        frame(&ctx, &mut state, &bridge, button(finish, false));
        let NativeGuiCommand::AnimatorControllerEdit { patch, .. } =
            bridge.pop_native_command().unwrap().command
        else {
            panic!("expected AnimatorControllerEdit");
        };
        assert_eq!(patch["name"], "Idle");
        let p = &patch["position"];
        assert!((p[0].as_f64().unwrap() as f32 * zoom - 60.).abs() < 0.01);
        assert!((p[1].as_f64().unwrap() as f32 * zoom - 30.).abs() < 0.01);
        assert_eq!(p[2].as_f64(), Some(7.));
        for down in [true, false] {
            frame(&ctx, &mut state, &bridge, button(overlay, down));
        }
        assert_eq!(state.animator_selected_state, None);
        assert!(bridge.pop_native_command().is_none());
        state.animator_controller_path = "Assets/Other.controller".into();
        frame(&ctx, &mut state, &bridge, vec![]);
        frame(&ctx, &mut state, &bridge, vec![]);
        assert_eq!(
            bridge.pop_native_read().unwrap(),
            NativeGuiRequest::AnimatorControllerInspect {
                path: state.animator_controller_path.clone(),
            }
        );
        assert!(state.animator_controller_raw.is_null());
        state.status_toast = Some((
            "animator_controller_inspect: Asset not found".into(),
            std::time::Instant::now(),
        ));
        let out = frame(&ctx, &mut state, &bridge, vec![]);
        label(&out, "animator_controller_inspect: Asset not found");
        assert!(bridge.pop_native_read().is_none());
        assert!(bridge.pop_native_command().is_none());
    }

    #[test]
    fn pan_and_zoom_are_local_and_state_creation_uses_the_active_layer() {
        let ctx = Context::default();
        let mut state = EditorState::new(Default::default());
        state.theme.apply_to_egui(&ctx);
        let bridge = EditorBridge::new(Default::default());
        state.animator_controller_path = "Assets/Move.controller".into();
        state.animator_controller_raw =
            json!({"path":state.animator_controller_path,"layers":[layer()],"parameters":[]});
        frame(&ctx, &mut state, &bridge, vec![]);
        let start = pos2(400., 400.);
        let pan = state.animator_pan;
        frame(&ctx, &mut state, &bridge, button(start, true));
        let delta = vec2(70., 35.);
        frame(
            &ctx,
            &mut state,
            &bridge,
            vec![Event::PointerMoved(start + delta)],
        );
        frame(&ctx, &mut state, &bridge, button(start + delta, false));
        assert!((state.animator_pan - pan - delta).length() < 0.01);
        let zoom = state.animator_zoom;
        let out = frame(
            &ctx,
            &mut state,
            &bridge,
            vec![Event::PointerMoved(start), Event::Zoom(1.25)],
        );
        assert!(state.animator_zoom > zoom);
        assert!(bridge.pop_native_command().is_none());
        let plus = label(&out, "+ State");
        for down in [true, false] {
            frame(&ctx, &mut state, &bridge, button(plus, down));
        }
        let out = frame(&ctx, &mut state, &bridge, vec![]);
        let field = label(&out, "Name");
        for down in [true, false] {
            frame(&ctx, &mut state, &bridge, button(field, down));
        }
        let out = frame(&ctx, &mut state, &bridge, vec![Event::Text("Stop".into())]);
        let create = label(&out, "Create");
        for down in [true, false] {
            frame(&ctx, &mut state, &bridge, button(create, down));
        }
        let NativeGuiCommand::AnimatorControllerEdit { patch, .. } =
            bridge.pop_native_command().unwrap().command
        else {
            panic!("expected AnimatorControllerEdit");
        };
        assert_eq!(
            patch,
            json!({"path":"Assets/Move.controller","layer":0,"op":"add_state","name":"Stop"})
        );
    }

    #[test]
    fn parameter_names_cannot_silently_replace_existing_defaults() {
        let ctx = Context::default();
        let mut state = EditorState::new(Default::default());
        state.theme.apply_to_egui(&ctx);
        let bridge = EditorBridge::new(Default::default());
        state.animator_controller_path = "Assets/Move.controller".into();
        state.animator_controller_raw = json!({
            "path":state.animator_controller_path,
            "layers":[layer()],
            "parameters":[{"name":"Moving","type":"Bool","defaultBool":true}]
        });
        frame(&ctx, &mut state, &bridge, vec![]);
        for text in ["Parameters", "Parameter name"] {
            let out = frame(&ctx, &mut state, &bridge, vec![]);
            let pos = label(&out, text);
            for down in [true, false] {
                frame(&ctx, &mut state, &bridge, button(pos, down));
            }
        }
        let out = frame(
            &ctx,
            &mut state,
            &bridge,
            vec![Event::Text("Moving".into())],
        );
        label(&out, "Name already in use");
        let add = label(&out, "+ Add");
        for down in [true, false] {
            frame(&ctx, &mut state, &bridge, button(add, down));
        }
        assert!(bridge.pop_native_command().is_none());
        let out = frame(&ctx, &mut state, &bridge, vec![]);
        let field = label(&out, "Moving");
        for down in [true, false] {
            frame(&ctx, &mut state, &bridge, button(field, down));
        }
        let out = frame(
            &ctx,
            &mut state,
            &bridge,
            vec![
                Event::Key {
                    key: egui::Key::End,
                    pressed: true,
                    repeat: false,
                    physical_key: None,
                    modifiers: Default::default(),
                },
                Event::Text("Speed".into()),
            ],
        );
        let add = label(&out, "+ Add");
        for down in [true, false] {
            frame(&ctx, &mut state, &bridge, button(add, down));
        }
        let NativeGuiCommand::AnimatorControllerEdit { patch, .. } =
            bridge.pop_native_command().unwrap().command
        else {
            panic!("expected AnimatorControllerEdit");
        };
        assert_eq!(
            patch,
            json!({"path":"Assets/Move.controller","layer":0,"op":"add_parameter","name":"MovingSpeed","type":"Float"})
        );
    }

    #[test]
    fn creating_a_transition_keeps_the_selected_source_and_layer() {
        let ctx = Context::default();
        let mut state = EditorState::new(Default::default());
        state.theme.apply_to_egui(&ctx);
        let bridge = EditorBridge::new(Default::default());
        state.animator_controller_path = "Assets/Move.controller".into();
        state.animator_controller_raw = json!({"path":state.animator_controller_path,"layers":[{"name":"Base","states":[]},layer()],"parameters":[]});
        frame(&ctx, &mut state, &bridge, vec![]);
        for text in [
            "Main",
            "Entry",
            "+ Transition",
            "Destination",
            "Idle",
            "Create",
        ] {
            let out = frame(&ctx, &mut state, &bridge, vec![]);
            let pos = label(&out, text);
            for down in [true, false] {
                frame(&ctx, &mut state, &bridge, button(pos, down));
            }
        }
        let NativeGuiCommand::AnimatorControllerEdit { patch, .. } =
            bridge.pop_native_command().unwrap().command
        else {
            panic!("expected AnimatorControllerEdit");
        };
        assert_eq!(
            patch,
            json!({"path":"Assets/Move.controller","op":"add_transition","layer":1,"from":"Entry","to":"Idle"})
        );
        assert!(bridge.pop_native_command().is_none());
    }
}
