//! Reusable Unity-style custom widgets and crisp vector icons painted directly with `egui::Painter`.

use crate::theme::{FIELD_FONT, FIELD_HEIGHT, LABEL_FONT, Theme};
use egui::{
    Align2, Color32, CornerRadius, FontId, Pos2, Rect, Response, Sense, Stroke, Ui, pos2, vec2,
};

include!(concat!(env!("OUT_DIR"), "/icons.rs"));

pub fn paint_icon(painter: &egui::Painter, rect: Rect, icon: IconKind, color: Color32) {
    if !painter.is_visible() || !painter.clip_rect().intersects(rect) {
        return;
    }
    let ctx = painter.ctx();
    let key = egui::Id::NULL.with("unbound_icon_atlas");
    let texture = ctx
        .data(|d| d.get_temp::<egui::TextureId>(key))
        .unwrap_or_else(|| {
            let alpha = include_bytes!(concat!(env!("OUT_DIR"), "/icons.alpha"));
            let image = egui::ColorImage::new(
                ATLAS_SIZE,
                alpha
                    .iter()
                    .map(|&a| Color32::from_white_alpha(a))
                    .collect(),
            );
            let handle = ctx.load_texture("editor-icons", image, egui::TextureOptions::LINEAR);
            let id = handle.id();
            ctx.data_mut(|d| {
                d.insert_temp(key, id);
                d.insert_temp(key, handle);
            });
            id
        });
    let ppp = ctx.pixels_per_point();
    let pixels = (rect.width().min(rect.height()) * ppp).round().max(1.) as usize;
    let side = pixels as f32 / ppp;
    let level = ICON_SIZES
        .partition_point(|&s| s < pixels)
        .min(ICON_SIZES.len() - 1);
    let (top, columns, stride) = ICON_ROWS[level];
    let x = (icon as usize % columns) * stride + 1;
    let y = top + (icon as usize / columns) * stride + 1;
    let size = ICON_SIZES[level] as f32;
    let atlas = vec2(ATLAS_SIZE[0] as f32, ATLAS_SIZE[1] as f32);
    let start = vec2(x as f32, y as f32);
    let uv = Rect::from_min_size((start / atlas).to_pos2(), vec2(size, size) / atlas);
    // Avoid a second blur from sampling half a texel off the device-pixel grid.
    let origin = rect.center() - vec2(side, side) * 0.5;
    let dest = Rect::from_min_size(
        pos2(
            (origin.x * ppp).round() / ppp,
            (origin.y * ppp).round() / ppp,
        ),
        vec2(side, side),
    );
    painter.image(texture, dest, uv, color);
}

/// Drag-and-drop highlight state for an Inspector `ObjectField`.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum ObjectDropHighlight {
    #[default]
    None,
    Valid,
    Invalid,
}

/// Split interaction outcomes for an Inspector `ObjectField`: body click pings/highlights the
/// assigned reference, the right-hand `⊙` bullseye opens the Object Picker, and hovering/releasing
/// an active drag assigns a compatible object or asset.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct ObjectFieldResult {
    pub body_clicked: bool,
    pub picker_clicked: bool,
    pub hovered: bool,
}

/// Modifier scaling for numeric label and axis-tag drag-scrubbing:
/// `Shift` accelerates (5x), `Alt` or `Ctrl`/`Cmd` switches to fine precision (0.1x).
pub fn drag_scrub_speed_multiplier(modifiers: egui::Modifiers) -> f64 {
    if modifiers.shift {
        5.0
    } else if modifiers.alt || modifiers.ctrl || modifiers.command {
        0.1
    } else {
        1.0
    }
}

/// Unity-style ObjectField with split hit regions (body click pings assigned object, right-edge
/// bullseye `⊙` opens picker), drag-and-drop highlight feedback, and mixed-value (`—`) display.
#[allow(clippy::too_many_arguments)]
pub fn object_field_ex(
    ui: &mut Ui,
    theme: &Theme,
    width: f32,
    name: &str,
    missing: bool,
    assigned: bool,
    mixed: bool,
    drop_highlight: ObjectDropHighlight,
) -> (Response, ObjectFieldResult) {
    let (rect, outer_resp) =
        ui.allocate_exact_size(vec2(width.max(FIELD_HEIGHT), FIELD_HEIGHT), Sense::hover());
    let button = Rect::from_min_size(
        pos2(rect.right() - FIELD_HEIGHT, rect.top()),
        vec2(FIELD_HEIGHT, FIELD_HEIGHT),
    );
    let body = Rect::from_min_max(rect.min, pos2(button.left(), rect.bottom()));

    let body_resp = ui.interact(body, outer_resp.id.with("obj_body"), Sense::click());
    let picker_resp = ui.interact(button, outer_resp.id.with("obj_picker"), Sense::click());
    let hover =
        (outer_resp.hovered() || body_resp.hovered() || picker_resp.hovered()) && ui.is_enabled();

    let (fill, border, stroke_w) = match drop_highlight {
        ObjectDropHighlight::Valid => (theme.sem_prefab.linear_multiply(0.18), theme.sem_ok, 1.6),
        ObjectDropHighlight::Invalid => (theme.sem_err_bg, theme.sem_err, 1.5),
        ObjectDropHighlight::None => {
            let b = if hover {
                theme.sem_prefab
            } else if missing {
                theme.sem_err
            } else {
                theme.border
            };
            let f = if missing {
                theme.sem_err_bg
            } else {
                theme.input
            };
            (f, b, 1.0)
        }
    };

    ui.painter().rect(
        rect,
        theme.small_radius(),
        fill,
        Stroke::new(stroke_w, border),
        egui::StrokeKind::Inside,
    );
    let fg = if missing {
        theme.sem_err
    } else if mixed {
        theme.text_2
    } else if assigned {
        theme.text
    } else {
        theme.text_2
    };
    let display_name = if mixed { "—" } else { name };
    let label = Rect::from_min_max(rect.left_top() + vec2(8., 0.), button.left_bottom());
    if label.width() > 0. {
        let mut job = egui::text::LayoutJob::simple_singleline(
            display_name.to_owned(),
            FontId::proportional(FIELD_FONT),
            fg,
        );
        job.wrap = egui::text::TextWrapping::truncate_at_width(label.width());
        let text = ui.painter().layout_job(job);
        ui.painter().with_clip_rect(label).galley(
            label.left_center() - vec2(0., text.size().y * 0.5),
            text,
            fg,
        );
    }
    paint_icon(
        ui.painter(),
        Rect::from_center_size(button.center(), vec2(16., 16.)),
        IconKind::ObjectPicker,
        if picker_resp.hovered() || hover {
            theme.sem_prefab
        } else {
            theme.text_2
        },
    );
    if body_resp.hovered() || picker_resp.hovered() {
        ui.ctx().set_cursor_icon(egui::CursorIcon::PointingHand);
    }
    let result = ObjectFieldResult {
        body_clicked: body_resp.clicked(),
        picker_clicked: picker_resp.clicked(),
        hovered: hover,
    };
    let merged = body_resp.union(picker_resp).on_hover_text(display_name);
    (merged, result)
}

/// The right edge is reserved before laying out the name, even for a missing reference.
pub fn object_field(
    ui: &mut Ui,
    theme: &Theme,
    width: f32,
    name: &str,
    missing: bool,
    assigned: bool,
) -> Response {
    let (resp, _) = object_field_ex(
        ui,
        theme,
        width,
        name,
        missing,
        assigned,
        false,
        ObjectDropHighlight::None,
    );
    resp
}

/// Indeterminate-capable checkbox for multi-object Inspector editing (`mixed = true` draws `—`).
pub fn checkbox_mixed(
    ui: &mut Ui,
    theme: &Theme,
    checked: &mut bool,
    mixed: bool,
    label: &str,
) -> Response {
    if !mixed {
        return ui.checkbox(checked, label);
    }
    let mut resp = ui
        .horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 5.0;
            let (rect, r) = ui.allocate_exact_size(vec2(14.0, 14.0), Sense::click());
            let bg = if r.hovered() {
                theme.hover
            } else {
                theme.input
            };
            ui.painter().rect(
                rect,
                CornerRadius::same(3),
                bg,
                Stroke::new(
                    1.0,
                    if r.hovered() {
                        theme.sem_prefab
                    } else {
                        theme.border_strong
                    },
                ),
                egui::StrokeKind::Inside,
            );
            let y = rect.center().y;
            ui.painter().line_segment(
                [pos2(rect.left() + 3.0, y), pos2(rect.right() - 3.0, y)],
                Stroke::new(1.8, theme.text),
            );
            if !label.is_empty() {
                ui.label(
                    egui::RichText::new(label)
                        .size(LABEL_FONT)
                        .color(theme.text_2),
                );
            }
            r
        })
        .inner;
    if resp.clicked() {
        *checked = true;
        resp.mark_changed();
    }
    resp
}

/// Allocates a small icon widget and paints `icon`.
pub fn icon_widget(ui: &mut Ui, size: f32, icon: IconKind, color: Color32) -> Response {
    let (rect, resp) = ui.allocate_exact_size(vec2(size, size), Sense::hover());
    if ui.is_rect_visible(rect) {
        paint_icon(ui.painter(), rect, icon, color);
    }
    resp
}

/// Toolbar icon toggle button matching the approved `Noir` segmented bar look.
pub fn toolbar_icon_btn(
    ui: &mut Ui,
    theme: &Theme,
    active: bool,
    play_tint: bool,
    icon: IconKind,
    tooltip: &str,
) -> Response {
    let (rect, resp) = ui.allocate_exact_size(
        vec2(
            if matches!(
                icon,
                IconKind::Play | IconKind::Stop | IconKind::Pause | IconKind::Step
            ) {
                42.
            } else {
                32.
            },
            25.,
        ),
        Sense::click(),
    );
    if ui.is_rect_visible(rect) {
        let fill = if active && play_tint {
            theme.sem_play
        } else if active {
            theme.selected_strong
        } else if resp.hovered() {
            theme.hover
        } else if matches!(
            icon,
            IconKind::Speaker | IconKind::Grid | IconKind::Light | IconKind::Refresh
        ) {
            Color32::TRANSPARENT
        } else {
            theme.elevated
        };
        let fg = if active && play_tint {
            Color32::WHITE
        } else {
            theme.text
        };
        ui.painter().rect_filled(rect, theme.small_radius(), fill);
        let icon_rect = Rect::from_center_size(rect.center(), vec2(16.0, 16.0));
        paint_icon(ui.painter(), icon_rect, icon, fg);
    }
    resp.on_hover_text(tooltip)
}

pub fn field_combo(
    ui: &Ui,
    theme: &Theme,
    id: impl std::hash::Hash + std::fmt::Debug,
    text: impl Into<String>,
) -> egui::ComboBox<'static> {
    egui::ComboBox::from_id_salt(id)
        .icon(combo_arrow)
        .width(ui.available_width())
        .selected_text(crate::theme::field_text(text, theme))
        .truncate()
}

pub fn field_edit(value: &mut String) -> egui::TextEdit<'_> {
    egui::TextEdit::singleline(value)
        .desired_width(f32::INFINITY)
        .clip_text(true)
        .font(FontId::proportional(FIELD_FONT))
        .min_size(vec2(0., FIELD_HEIGHT))
        .align(Align2::LEFT_CENTER)
}

pub fn action_button(theme: &Theme, title: &str) -> egui::Button<'static> {
    egui::Button::new(
        egui::RichText::new(title)
            .size(LABEL_FONT)
            .color(theme.text),
    )
    .fill(theme.elevated.lerp_to_gamma(theme.text, 0.045))
    .stroke(Stroke::NONE)
    .min_size(vec2(0., FIELD_HEIGHT))
    .corner_radius(theme.small_radius())
}

pub fn combo_arrow(ui: &Ui, rect: Rect, visuals: &egui::style::WidgetVisuals, _: bool) {
    paint_icon(
        ui.painter(),
        Rect::from_center_size(rect.center(), vec2(12., 12.)),
        IconKind::ChevronDown,
        visuals.fg_stroke.color,
    );
}

/// Toolbar menus share the same height and trailing chevron as icon-only menus.
pub fn toolbar_menu(
    ui: &mut Ui,
    theme: &Theme,
    icon: Option<IconKind>,
    label: &str,
    raised: bool,
    contents: impl FnOnce(&mut Ui),
) {
    let text = ui.painter().layout_no_wrap(
        label.to_owned(),
        FontId::proportional(LABEL_FONT),
        theme.text,
    );
    let leading = if icon.is_some() { 22. } else { 0. };
    let (rect, r) =
        ui.allocate_exact_size(vec2(leading + text.size().x + 34., 25.), Sense::click());
    let pop = egui::Popup::menu(&r);
    if raised || r.hovered() || pop.is_open() {
        ui.painter().rect_filled(
            rect,
            theme.small_radius(),
            if r.hovered() || pop.is_open() {
                theme.hover
            } else {
                theme.elevated
            },
        );
    }
    if let Some(icon) = icon {
        paint_icon(
            ui.painter(),
            Rect::from_center_size(rect.left_center() + vec2(15., 0.), vec2(16., 16.)),
            icon,
            theme.text,
        );
    }
    let pos = rect.left_center() + vec2(8. + leading, -text.size().y * 0.5);
    ui.painter().galley(pos, text, theme.text);
    paint_icon(
        ui.painter(),
        Rect::from_center_size(rect.right_center() - vec2(13., 0.), vec2(12., 12.)),
        IconKind::ChevronDown,
        theme.text_2,
    );
    pop.show(contents);
}

pub fn icon_menu(
    ui: &mut Ui,
    theme: &Theme,
    icon: IconKind,
    tip: &str,
    arrow: bool,
    contents: impl FnOnce(&mut Ui),
) -> egui::InnerResponse<Option<()>> {
    let (rect, resp) =
        ui.allocate_exact_size(vec2(if arrow { 40. } else { 18. }, 25.), Sense::click());
    let resp = resp.on_hover_text(tip);
    let popup = egui::Popup::menu(&resp);
    if resp.hovered() || popup.is_open() {
        ui.painter()
            .rect_filled(rect, theme.small_radius(), theme.hover);
    }
    let center = rect.center();
    paint_icon(
        ui.painter(),
        Rect::from_center_size(
            center - vec2(if arrow { 7. } else { 0. }, 0.),
            vec2(16., 16.),
        ),
        icon,
        theme.text,
    );
    if arrow {
        paint_icon(
            ui.painter(),
            Rect::from_center_size(center + vec2(10., 0.), vec2(12., 12.)),
            IconKind::ChevronDown,
            theme.text_2,
        );
    }
    let inner = popup.show(contents).map(|x| x.inner);
    egui::InnerResponse::new(inner, resp)
}

/// Reserve a separate row for commands so long forms can scroll independently.
pub(crate) fn action_footer(ui: &mut Ui, theme: &Theme, id: &str, body: impl FnOnce(&mut Ui)) {
    egui::Panel::bottom(ui.scope_id().with(id))
        .resizable(false)
        .frame(
            egui::Frame::NONE
                .fill(theme.chrome)
                .inner_margin(egui::Margin::symmetric(12, 7)),
        )
        .show(ui, |ui| {
            ui.spacing_mut().interact_size.y = 27.;
            ui.horizontal_wrapped(body);
        });
}

/// Toolbar text toggle button (e.g. `Pivot` / `Center`, `Local` / `Global`).
pub fn toolbar_text_btn(
    ui: &mut Ui,
    theme: &Theme,
    active: bool,
    label: &str,
    tooltip: &str,
) -> Response {
    toolbar_label(ui, theme, active, None, label, tooltip)
}

pub fn toolbar_label(
    ui: &mut Ui,
    theme: &Theme,
    active: bool,
    icon: Option<IconKind>,
    label: &str,
    tooltip: &str,
) -> Response {
    let galley = ui.painter().layout_no_wrap(
        label.to_string(),
        FontId::proportional(LABEL_FONT),
        if active { theme.text } else { theme.text_2 },
    );
    let extra = if icon.is_some() { 22. } else { 0. };
    let desired = vec2(galley.size().x + 16.0 + extra, 25.0);
    let (rect, resp) = ui.allocate_exact_size(desired, Sense::click());
    if ui.is_rect_visible(rect) {
        let fill = if active {
            theme.selected_strong
        } else if resp.hovered() {
            theme.hover
        } else if icon.is_some() {
            theme.elevated
        } else {
            Color32::TRANSPARENT
        };
        ui.painter().rect_filled(rect, theme.small_radius(), fill);
        let text_color = if active || resp.hovered() {
            theme.text
        } else {
            theme.text_2
        };
        if let Some(icon) = icon {
            paint_icon(
                ui.painter(),
                Rect::from_center_size(rect.left_center() + vec2(15., 0.), vec2(15., 15.)),
                icon,
                text_color,
            );
        }
        ui.painter().text(
            rect.center() + vec2(extra * 0.5, 0.),
            Align2::CENTER_CENTER,
            label,
            FontId::proportional(LABEL_FONT),
            text_color,
        );
    }
    resp.on_hover_text(tooltip)
}

pub fn small_action(
    ui: &mut Ui,
    theme: &Theme,
    icon: IconKind,
    tip: &str,
    active: bool,
) -> Response {
    let (rect, resp) = ui.allocate_exact_size(vec2(21., 22.), Sense::click());
    if resp.hovered() || active {
        ui.painter().rect_filled(
            rect,
            theme.small_radius(),
            if active {
                theme.selected_strong
            } else {
                theme.hover
            },
        );
    }
    paint_icon(
        ui.painter(),
        Rect::from_center_size(rect.center(), vec2(15., 15.)),
        icon,
        theme.text_2,
    );
    resp.on_hover_text(tip)
}

/// Align the editing baseline, placeholder, magnifier and clear action to one centerline.
pub fn search_field(ui: &mut Ui, theme: &Theme, text: &mut String, hint: &str) -> bool {
    search_input(ui, theme, text, hint, ui.auto_id_with("search_edit")).changed()
}

pub fn search_input(
    ui: &mut Ui,
    theme: &Theme,
    text: &mut String,
    hint: &str,
    id: egui::Id,
) -> Response {
    let (rect, _) = ui.allocate_exact_size(
        vec2(ui.available_width().max(42.), FIELD_HEIGHT),
        Sense::hover(),
    );
    ui.painter().rect(
        rect,
        theme.small_radius(),
        theme.input,
        Stroke::new(1., theme.border_strong),
        egui::StrokeKind::Inside,
    );
    let center = rect.center().y;
    paint_icon(
        ui.painter(),
        Rect::from_center_size(pos2(rect.left() + 15., center), vec2(14., 14.)),
        IconKind::Search,
        theme.text_3,
    );
    let clear = !text.is_empty() && rect.width() > 65.;
    let edit = Rect::from_min_max(
        rect.min + vec2(28., 1.),
        rect.max - vec2(if clear { 23. } else { 5. }, 1.),
    );
    let mut field = ui.new_child(
        egui::UiBuilder::new()
            .max_rect(edit)
            .layout(egui::Layout::left_to_right(egui::Align::Center)),
    );
    field.set_clip_rect(edit.intersect(ui.clip_rect()));
    let mut resp = field.add(
        egui::TextEdit::singleline(text)
            .id(id)
            .font(FontId::proportional(FIELD_FONT))
            .margin(egui::Margin::ZERO)
            .align(Align2::LEFT_CENTER)
            .frame(egui::Frame::NONE)
            .desired_width(edit.width())
            .min_size(edit.size())
            .clip_text(true),
    );
    if text.is_empty() && !resp.has_focus() {
        field.painter().text(
            edit.left_center(),
            Align2::LEFT_CENTER,
            hint,
            FontId::proportional(FIELD_FONT),
            theme.text_3,
        );
    }
    if clear {
        let x = Rect::from_center_size(rect.right_center() - vec2(12., 0.), vec2(20., 20.));
        let r = ui.interact(x, resp.id.with("clear"), Sense::click());
        paint_icon(
            ui.painter(),
            Rect::from_center_size(x.center(), vec2(13., 13.)),
            IconKind::Close,
            if r.hovered() {
                theme.text
            } else {
                theme.text_3
            },
        );
        if r.clicked() {
            text.clear();
            resp.request_focus();
            resp.mark_changed();
        }
    }
    resp
}

/// W-axis purple accent matching the editor palette (`#8B5CF6`).
const SEM_W: Color32 = Color32::from_rgb(0x8B, 0x5C, 0xF6);

/// Applies borderless DragValue visuals inside a unified `.num-box` cell scope.
fn apply_borderless_drag_style(
    child: &mut Ui,
    theme: &Theme,
    field_rect: Rect,
    has_left_tag: bool,
) {
    let inner_r = if has_left_tag {
        CornerRadius {
            nw: 0,
            sw: 0,
            ne: 3,
            se: 3,
        }
    } else {
        CornerRadius::same(3)
    };
    let style = child.style_mut();
    style.drag_value_text_style = if has_left_tag && field_rect.width() < 36. {
        egui::TextStyle::Small
    } else {
        egui::TextStyle::Button
    };
    style.spacing.button_padding = vec2(if has_left_tag { 1. } else { 7. }, 0.0);
    style.spacing.interact_size = vec2(field_rect.width().max(1.0), field_rect.height().max(1.0));
    let v = &mut style.visuals;
    v.extreme_bg_color = Color32::TRANSPARENT;
    v.selection.stroke = Stroke::NONE;
    v.widgets.inactive.bg_fill = Color32::TRANSPARENT;
    v.widgets.inactive.weak_bg_fill = Color32::TRANSPARENT;
    v.widgets.inactive.bg_stroke = Stroke::NONE;
    v.widgets.inactive.corner_radius = inner_r;
    v.widgets.hovered.bg_fill = theme.hover;
    v.widgets.hovered.weak_bg_fill = theme.hover;
    v.widgets.hovered.bg_stroke = Stroke::NONE;
    v.widgets.hovered.corner_radius = inner_r;
    v.widgets.active.bg_fill = theme.selected;
    v.widgets.active.weak_bg_fill = theme.selected;
    v.widgets.active.bg_stroke = Stroke::NONE;
    v.widgets.active.corner_radius = inner_r;
}

// Keep enough space for a signed decimal when the Inspector is docked narrowly.
fn axis_tag_width(cell_width: f32) -> f32 {
    (cell_width - 38.).clamp(13., 20.)
}

/// Drag/edit lifecycle reported by interactive numeric and vector fields so callers can
/// preview continuously while scrubbing and commit a single Undo group on pointer release.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct DragChange {
    pub changed: bool,
    pub dragging: bool,
    pub stopped: bool,
}

impl DragChange {
    pub fn from_response(resp: &Response) -> Self {
        Self {
            changed: resp.changed(),
            dragging: resp.dragged(),
            stopped: resp.drag_stopped(),
        }
    }

    pub fn merge(self, other: Self) -> Self {
        Self {
            changed: self.changed || other.changed,
            dragging: self.dragging || other.dragging,
            stopped: self.stopped || other.stopped,
        }
    }
}

/// Unified single-bordered `.num-box` + flush `.axis-tag` numeric drag-scrub field (`f32`)
/// supporting multi-object mixed-value (`—`) display and `Shift` (fast) / `Alt`/`Ctrl` (fine)
/// label scrubbing modifiers.
#[allow(clippy::too_many_arguments)]
pub fn axis_drag_f32_mixed_drag(
    ui: &mut Ui,
    theme: &Theme,
    axis: &str,
    axis_color: Color32,
    neutral_tag: bool,
    value: &mut f32,
    speed: f64,
    width: f32,
    mixed: bool,
) -> (Response, DragChange) {
    let cell_w = width.max(32.0);
    let total_h = FIELD_HEIGHT;
    let tag_w = axis_tag_width(cell_w);
    let (outer, outer_resp) = ui.allocate_exact_size(vec2(cell_w, total_h), Sense::hover());
    let inner = outer.shrink(1.0);
    let tag_rect = Rect::from_min_size(inner.min, vec2(tag_w, inner.height()));
    let field_rect = Rect::from_min_max(pos2(tag_rect.right(), inner.top()), inner.max);

    // 1. Unified outer fill + flush left axis-tag strip
    ui.painter()
        .rect_filled(outer, CornerRadius::same(4), theme.input);
    let (tag_bg, tag_fg) = if neutral_tag {
        (theme.elevated, theme.text_2)
    } else {
        (theme.input, axis_color.lerp_to_gamma(theme.text, 0.27))
    };
    ui.painter().rect_filled(
        tag_rect,
        CornerRadius {
            nw: 3,
            sw: 3,
            ne: 0,
            se: 0,
        },
        tag_bg,
    );
    if neutral_tag {
        ui.painter().line_segment(
            [
                pos2(tag_rect.right(), tag_rect.top()),
                pos2(tag_rect.right(), tag_rect.bottom()),
            ],
            Stroke::new(1.0, theme.border),
        );
    }
    ui.painter().text(
        tag_rect.center(),
        Align2::CENTER_CENTER,
        axis,
        FontId::new(11.5, crate::theme::heading_family()),
        tag_fg,
    );

    // 2. Scrubbing on the left axis tag (with Shift=5x fast, Alt/Ctrl=0.1x fine)
    let modifiers = ui.input(|i| i.modifiers);
    let eff_speed = speed * drag_scrub_speed_multiplier(modifiers);
    let tag_resp = ui.interact(
        tag_rect,
        outer_resp.id.with(("axis_tag", axis)),
        Sense::drag(),
    );
    let mut tag_changed = false;
    if tag_resp.hovered() || tag_resp.dragged() {
        ui.ctx().set_cursor_icon(egui::CursorIcon::ResizeHorizontal);
    }
    if tag_resp.dragged() {
        let dx = tag_resp.drag_delta().x;
        if dx.abs() > 0.0 {
            *value += dx * (eff_speed as f32);
            tag_changed = true;
        }
    }

    // 3. Borderless DragValue inside remaining width
    let mut child = ui.new_child(egui::UiBuilder::new().max_rect(field_rect).layout(
        egui::Layout::left_to_right(egui::Align::Center).with_main_align(egui::Align::Min),
    ));
    child.set_clip_rect(field_rect.intersect(ui.clip_rect()));
    apply_borderless_drag_style(&mut child, theme, field_rect, true);
    let show_dash = mixed && !tag_changed;
    let mut dv_resp = child.add(
        egui::DragValue::new(value)
            .speed(eff_speed)
            .max_decimals(3)
            .custom_formatter(move |v, _| {
                if show_dash {
                    "—".to_string()
                } else {
                    format!("{}", (v * 1000.).round() / 1000. + 0.)
                }
            })
            .min_size(vec2(
                field_rect.width().max(1.0),
                field_rect.height().max(1.0),
            ))
            .clip_text(true),
    );
    if tag_changed {
        dv_resp.mark_changed();
    }

    // 4. Outer 1px border (highlights on hover or focus/drag)
    let is_focused = dv_resp.has_focus() || dv_resp.dragged() || tag_resp.dragged();
    let is_hovered = outer_resp.hovered() || dv_resp.hovered() || tag_resp.hovered();
    let border_col = if is_focused {
        theme.sem_prefab
    } else if is_hovered {
        theme.border_strong
    } else {
        theme.border
    };
    ui.painter().rect_stroke(
        outer,
        CornerRadius::same(4),
        Stroke::new(1.0, border_col),
        egui::StrokeKind::Inside,
    );

    let drag = DragChange {
        changed: dv_resp.changed() || tag_changed,
        dragging: dv_resp.dragged() || tag_resp.dragged(),
        stopped: dv_resp.drag_stopped() || tag_resp.drag_stopped(),
    };
    (dv_resp, drag)
}

/// Unified single-bordered `.num-box` + flush `.axis-tag` numeric drag-scrub field (`f32`)
/// returning both the widget response and merged axis-tag + drag-value drag lifecycle.
#[allow(clippy::too_many_arguments)]
pub fn axis_drag_f32_styled_drag(
    ui: &mut Ui,
    theme: &Theme,
    axis: &str,
    axis_color: Color32,
    neutral_tag: bool,
    value: &mut f32,
    speed: f64,
    width: f32,
) -> (Response, DragChange) {
    axis_drag_f32_mixed_drag(
        ui,
        theme,
        axis,
        axis_color,
        neutral_tag,
        value,
        speed,
        width,
        false,
    )
}

/// Unified single-bordered `.num-box` + flush `.axis-tag` numeric drag-scrub field (`f32`).
/// When `neutral_tag` is `true`, the left tag uses subtle `theme.elevated` fill with `theme.text_2`
/// text (ideal for `Rect` X/Y/W/H cells).
#[allow(clippy::too_many_arguments)]
pub fn axis_drag_f32_styled(
    ui: &mut Ui,
    theme: &Theme,
    axis: &str,
    axis_color: Color32,
    neutral_tag: bool,
    value: &mut f32,
    speed: f64,
    width: f32,
) -> Response {
    axis_drag_f32_styled_drag(
        ui,
        theme,
        axis,
        axis_color,
        neutral_tag,
        value,
        speed,
        width,
    )
    .0
}

/// Unity-style RGB axis-tagged numeric drag-scrub field (`X`, `Y`, `Z`, `W`).
pub fn axis_drag_f32(
    ui: &mut Ui,
    theme: &Theme,
    axis: &str,
    axis_color: Color32,
    value: &mut f32,
    speed: f64,
    width: f32,
) -> Response {
    axis_drag_f32_styled(ui, theme, axis, axis_color, false, value, speed, width)
}

/// Unified single-bordered `.num-box` + flush `.axis-tag` integer drag-scrub field (`i32`)
/// returning both the widget response and merged axis-tag + drag-value drag lifecycle.
#[allow(clippy::too_many_arguments)]
pub fn axis_drag_i32_drag(
    ui: &mut Ui,
    theme: &Theme,
    axis: &str,
    axis_color: Color32,
    neutral_tag: bool,
    value: &mut i32,
    width: f32,
) -> (Response, DragChange) {
    let cell_w = width.max(32.0);
    let total_h = FIELD_HEIGHT;
    let tag_w = axis_tag_width(cell_w);
    let (outer, outer_resp) = ui.allocate_exact_size(vec2(cell_w, total_h), Sense::hover());
    let inner = outer.shrink(1.0);
    let tag_rect = Rect::from_min_size(inner.min, vec2(tag_w, inner.height()));
    let field_rect = Rect::from_min_max(pos2(tag_rect.right(), inner.top()), inner.max);

    ui.painter()
        .rect_filled(outer, CornerRadius::same(4), theme.input);
    let (tag_bg, tag_fg) = if neutral_tag {
        (theme.elevated, theme.text_2)
    } else {
        (theme.input, axis_color.lerp_to_gamma(theme.text, 0.27))
    };
    ui.painter().rect_filled(
        tag_rect,
        CornerRadius {
            nw: 3,
            sw: 3,
            ne: 0,
            se: 0,
        },
        tag_bg,
    );
    if neutral_tag {
        ui.painter().line_segment(
            [
                pos2(tag_rect.right(), tag_rect.top()),
                pos2(tag_rect.right(), tag_rect.bottom()),
            ],
            Stroke::new(1.0, theme.border),
        );
    }
    ui.painter().text(
        tag_rect.center(),
        Align2::CENTER_CENTER,
        axis,
        FontId::new(11.5, crate::theme::heading_family()),
        tag_fg,
    );

    let tag_id = outer_resp.id.with(("axis_tag_i32", axis));
    let tag_resp = ui.interact(tag_rect, tag_id, Sense::drag());
    let mut tag_changed = false;
    if tag_resp.hovered() || tag_resp.dragged() {
        ui.ctx().set_cursor_icon(egui::CursorIcon::ResizeHorizontal);
    }
    if tag_resp.dragged() {
        let mult = drag_scrub_speed_multiplier(ui.input(|i| i.modifiers)) as f32;
        let mut accum = ui.data_mut(|d| d.get_temp::<f32>(tag_id).unwrap_or(0.0));
        accum += tag_resp.drag_delta().x * 0.25 * mult;
        let step = accum.trunc() as i32;
        if step != 0 {
            *value = value.saturating_add(step);
            accum -= step as f32;
            tag_changed = true;
        }
        ui.data_mut(|d| d.insert_temp(tag_id, accum));
    } else {
        ui.data_mut(|d| d.remove::<f32>(tag_id));
    }

    let mut child = ui.new_child(egui::UiBuilder::new().max_rect(field_rect).layout(
        egui::Layout::left_to_right(egui::Align::Center).with_main_align(egui::Align::Min),
    ));
    child.set_clip_rect(field_rect.intersect(ui.clip_rect()));
    apply_borderless_drag_style(&mut child, theme, field_rect, true);
    let mut dv_resp = child.add(
        egui::DragValue::new(value)
            .speed(0.5)
            .min_decimals(0)
            .max_decimals(0)
            .min_size(vec2(
                field_rect.width().max(1.0),
                field_rect.height().max(1.0),
            ))
            .clip_text(true),
    );
    if tag_changed {
        dv_resp.mark_changed();
    }

    let is_focused = dv_resp.has_focus() || dv_resp.dragged() || tag_resp.dragged();
    let is_hovered = outer_resp.hovered() || dv_resp.hovered() || tag_resp.hovered();
    let border_col = if is_focused {
        theme.sem_prefab
    } else if is_hovered {
        theme.border_strong
    } else {
        theme.border
    };
    ui.painter().rect_stroke(
        outer,
        CornerRadius::same(4),
        Stroke::new(1.0, border_col),
        egui::StrokeKind::Inside,
    );

    let drag = DragChange {
        changed: dv_resp.changed() || tag_changed,
        dragging: dv_resp.dragged() || tag_resp.dragged(),
        stopped: dv_resp.drag_stopped() || tag_resp.drag_stopped(),
    };
    (dv_resp, drag)
}

/// Unified single-bordered `.num-box` + flush `.axis-tag` integer drag-scrub field (`i32`).
#[allow(clippy::too_many_arguments)]
pub fn axis_drag_i32(
    ui: &mut Ui,
    theme: &Theme,
    axis: &str,
    axis_color: Color32,
    neutral_tag: bool,
    value: &mut i32,
    width: f32,
) -> Response {
    axis_drag_i32_drag(ui, theme, axis, axis_color, neutral_tag, value, width).0
}

/// Sleek single-bordered `.num-box` drag input for scalar `f32` inspector properties with
/// optional mixed-value (`—`) display and `Shift`/`Alt`/`Ctrl` speed modifiers.
pub fn scalar_drag_f32_mixed(
    ui: &mut Ui,
    theme: &Theme,
    value: &mut f32,
    speed: f64,
    max_decimals: usize,
    mixed: bool,
) -> Response {
    let cell_w = ui.available_width().max(48.0);
    let total_h = FIELD_HEIGHT;
    let (outer, outer_resp) = ui.allocate_exact_size(vec2(cell_w, total_h), Sense::hover());
    let inner = outer.shrink(1.0);

    ui.painter()
        .rect_filled(outer, CornerRadius::same(4), theme.input);

    let eff_speed = speed * drag_scrub_speed_multiplier(ui.input(|i| i.modifiers));
    let mut child = ui.new_child(egui::UiBuilder::new().max_rect(inner).layout(
        egui::Layout::left_to_right(egui::Align::Center).with_main_align(egui::Align::Min),
    ));
    child.set_clip_rect(inner.intersect(ui.clip_rect()));
    apply_borderless_drag_style(&mut child, theme, inner, false);
    let dv_resp = child.add(
        egui::DragValue::new(value)
            .speed(eff_speed)
            .max_decimals(max_decimals)
            .custom_formatter(move |v, decimals| {
                if mixed {
                    "—".to_string()
                } else {
                    egui::emath::format_with_decimals_in_range(v, 0..=*decimals.end())
                }
            })
            .min_size(vec2(inner.width().max(1.0), inner.height().max(1.0)))
            .clip_text(true),
    );

    let is_focused = dv_resp.has_focus() || dv_resp.dragged();
    let is_hovered = outer_resp.hovered() || dv_resp.hovered();
    let border_col = if is_focused {
        theme.sem_prefab
    } else if is_hovered {
        theme.border_strong
    } else {
        theme.border
    };
    ui.painter().rect_stroke(
        outer,
        CornerRadius::same(4),
        Stroke::new(1.0, border_col),
        egui::StrokeKind::Inside,
    );
    dv_resp
}

/// Sleek single-bordered `.num-box` drag input for scalar `f32` inspector properties.
pub fn scalar_drag_f32(
    ui: &mut Ui,
    theme: &Theme,
    value: &mut f32,
    speed: f64,
    max_decimals: usize,
) -> Response {
    scalar_drag_f32_mixed(ui, theme, value, speed, max_decimals, false)
}

/// Sleek single-bordered `.num-box` drag input for scalar `i64` inspector properties with
/// optional mixed-value (`—`) display and `Shift`/`Alt`/`Ctrl` speed modifiers.
pub fn scalar_drag_i64_mixed(
    ui: &mut Ui,
    theme: &Theme,
    value: &mut i64,
    speed: f64,
    mixed: bool,
) -> Response {
    let cell_w = ui.available_width().max(48.0);
    let total_h = FIELD_HEIGHT;
    let (outer, outer_resp) = ui.allocate_exact_size(vec2(cell_w, total_h), Sense::hover());
    let inner = outer.shrink(1.0);

    ui.painter()
        .rect_filled(outer, CornerRadius::same(4), theme.input);

    let eff_speed = (speed * drag_scrub_speed_multiplier(ui.input(|i| i.modifiers))).max(0.05);
    let mut child = ui.new_child(egui::UiBuilder::new().max_rect(inner).layout(
        egui::Layout::left_to_right(egui::Align::Center).with_main_align(egui::Align::Min),
    ));
    child.set_clip_rect(inner.intersect(ui.clip_rect()));
    apply_borderless_drag_style(&mut child, theme, inner, false);
    let dv_resp = child.add(
        egui::DragValue::new(value)
            .speed(eff_speed)
            .min_decimals(0)
            .max_decimals(0)
            .custom_formatter(move |v, _| {
                if mixed {
                    "—".to_string()
                } else {
                    format!("{}", v.round() as i64)
                }
            })
            .min_size(vec2(inner.width().max(1.0), inner.height().max(1.0)))
            .clip_text(true),
    );

    let is_focused = dv_resp.has_focus() || dv_resp.dragged();
    let is_hovered = outer_resp.hovered() || dv_resp.hovered();
    let border_col = if is_focused {
        theme.sem_prefab
    } else if is_hovered {
        theme.border_strong
    } else {
        theme.border
    };
    ui.painter().rect_stroke(
        outer,
        CornerRadius::same(4),
        Stroke::new(1.0, border_col),
        egui::StrokeKind::Inside,
    );
    dv_resp
}

/// Sleek single-bordered `.num-box` drag input for scalar `i64` inspector properties.
pub fn scalar_drag_i64(ui: &mut Ui, theme: &Theme, value: &mut i64, speed: f64) -> Response {
    scalar_drag_i64_mixed(ui, theme, value, speed, false)
}

/// Unity-style 3-component `Vector3` field with per-axis mixed-value bitmask (`bit 0=X, 1=Y, 2=Z`)
/// returning both the merged drag lifecycle and the bitmask of axes changed on this frame.
pub fn vec3_editor_mixed_drag(
    ui: &mut Ui,
    theme: &Theme,
    v: &mut [f32; 3],
    speed: f64,
    mixed_mask: u8,
) -> (DragChange, u8) {
    let avail = ui.available_width().max(1.0);
    let gap = if avail >= 180. { 7. } else { 3. };
    let w = ((avail - gap * 2.0) / 3.0).floor().max(32.0);
    let mut change = DragChange::default();
    let mut axis_mask = 0u8;
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = gap;
        let cx = axis_drag_f32_mixed_drag(
            ui,
            theme,
            "X",
            theme.sem_x,
            false,
            &mut v[0],
            speed,
            w,
            (mixed_mask & 1) != 0,
        )
        .1;
        if cx.changed || cx.stopped {
            axis_mask |= 1;
        }
        change = change.merge(cx);

        let cy = axis_drag_f32_mixed_drag(
            ui,
            theme,
            "Y",
            theme.sem_y,
            false,
            &mut v[1],
            speed,
            w,
            (mixed_mask & 2) != 0,
        )
        .1;
        if cy.changed || cy.stopped {
            axis_mask |= 2;
        }
        change = change.merge(cy);

        let last_w = ui.available_width();
        let cz = axis_drag_f32_mixed_drag(
            ui,
            theme,
            "Z",
            theme.sem_z,
            false,
            &mut v[2],
            speed,
            last_w,
            (mixed_mask & 4) != 0,
        )
        .1;
        if cz.changed || cz.stopped {
            axis_mask |= 4;
        }
        change = change.merge(cz);
    });
    (change, axis_mask)
}

/// Unity-style 3-component `Vector3` field returning drag lifecycle for Undo coalescing.
pub fn vec3_editor_drag(ui: &mut Ui, theme: &Theme, v: &mut [f32; 3], speed: f64) -> DragChange {
    let avail = ui.available_width().max(1.0);
    let gap = if avail >= 180. { 7. } else { 3. };
    let w = ((avail - gap * 2.0) / 3.0).floor().max(32.0);
    let mut change = DragChange::default();
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = gap;
        change = change.merge(
            axis_drag_f32_styled_drag(ui, theme, "X", theme.sem_x, false, &mut v[0], speed, w).1,
        );
        change = change.merge(
            axis_drag_f32_styled_drag(ui, theme, "Y", theme.sem_y, false, &mut v[1], speed, w).1,
        );
        let last_w = ui.available_width();
        change = change.merge(
            axis_drag_f32_styled_drag(ui, theme, "Z", theme.sem_z, false, &mut v[2], speed, last_w)
                .1,
        );
    });
    change
}

/// Unity-style 3-component `Vector3` field with X red, Y green, Z blue tags.
pub fn vec3_editor(ui: &mut Ui, theme: &Theme, v: &mut [f32; 3], speed: f64) -> bool {
    vec3_editor_drag(ui, theme, v, speed).changed
}

/// Unity-style 2-component `Vector2` field returning drag lifecycle for Undo coalescing.
pub fn vec2_editor_drag(ui: &mut Ui, theme: &Theme, v: &mut [f32; 2], speed: f64) -> DragChange {
    let avail = ui.available_width().max(1.0);
    let gap = 4.0;
    let w = ((avail - gap) / 2.0).floor().max(32.0);
    let mut change = DragChange::default();
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = gap;
        change = change.merge(
            axis_drag_f32_styled_drag(ui, theme, "X", theme.sem_x, false, &mut v[0], speed, w).1,
        );
        change = change.merge(
            axis_drag_f32_styled_drag(ui, theme, "Y", theme.sem_y, false, &mut v[1], speed, w).1,
        );
    });
    change
}

/// Unity-style 2-component `Vector2` field with X red, Y green tags.
pub fn vec2_editor(ui: &mut Ui, theme: &Theme, v: &mut [f32; 2], speed: f64) -> bool {
    vec2_editor_drag(ui, theme, v, speed).changed
}

/// Unity-style 4-component `Vector4` / `Quaternion` field returning drag lifecycle for Undo coalescing.
pub fn vec4_editor_drag(ui: &mut Ui, theme: &Theme, v: &mut [f32; 4], speed: f64) -> DragChange {
    let avail = ui.available_width().max(1.0);
    let mut change = DragChange::default();
    if avail >= 184.0 {
        let gap = 3.0;
        let w = ((avail - gap * 3.0) / 4.0).floor().max(32.0);
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = gap;
            change = change.merge(
                axis_drag_f32_styled_drag(ui, theme, "X", theme.sem_x, false, &mut v[0], speed, w)
                    .1,
            );
            change = change.merge(
                axis_drag_f32_styled_drag(ui, theme, "Y", theme.sem_y, false, &mut v[1], speed, w)
                    .1,
            );
            change = change.merge(
                axis_drag_f32_styled_drag(ui, theme, "Z", theme.sem_z, false, &mut v[2], speed, w)
                    .1,
            );
            change = change.merge(
                axis_drag_f32_styled_drag(ui, theme, "W", SEM_W, false, &mut v[3], speed, w).1,
            );
        });
    } else {
        let gap = 4.0;
        let w = ((avail - gap) / 2.0).floor().max(32.0);
        ui.vertical(|ui| {
            ui.spacing_mut().item_spacing.y = 3.0;
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = gap;
                change = change.merge(
                    axis_drag_f32_styled_drag(
                        ui,
                        theme,
                        "X",
                        theme.sem_x,
                        false,
                        &mut v[0],
                        speed,
                        w,
                    )
                    .1,
                );
                change = change.merge(
                    axis_drag_f32_styled_drag(
                        ui,
                        theme,
                        "Y",
                        theme.sem_y,
                        false,
                        &mut v[1],
                        speed,
                        w,
                    )
                    .1,
                );
            });
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = gap;
                change = change.merge(
                    axis_drag_f32_styled_drag(
                        ui,
                        theme,
                        "Z",
                        theme.sem_z,
                        false,
                        &mut v[2],
                        speed,
                        w,
                    )
                    .1,
                );
                change = change.merge(
                    axis_drag_f32_styled_drag(ui, theme, "W", SEM_W, false, &mut v[3], speed, w).1,
                );
            });
        });
    }
    change
}

/// Unity-style 4-component `Vector4` / `Quaternion` field with X/Y/Z/W tags (`W` = `#8B5CF6`).
/// Automatically wraps cleanly into 2 rows of 2 cells when narrow to prevent horizontal overflow.
pub fn vec4_editor(ui: &mut Ui, theme: &Theme, v: &mut [f32; 4], speed: f64) -> bool {
    vec4_editor_drag(ui, theme, v, speed).changed
}

/// Unity-style 2x2 `Rect` field returning drag lifecycle for Undo coalescing.
pub fn rect_editor_drag(ui: &mut Ui, theme: &Theme, r: &mut [f32; 4], speed: f64) -> DragChange {
    let avail = ui.available_width().max(1.0);
    let gap = 4.0;
    let w = ((avail - gap) / 2.0).floor().max(32.0);
    let mut change = DragChange::default();
    ui.vertical(|ui| {
        ui.spacing_mut().item_spacing.y = 3.0;
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = gap;
            change = change.merge(
                axis_drag_f32_styled_drag(
                    ui,
                    theme,
                    "X",
                    theme.elevated,
                    true,
                    &mut r[0],
                    speed,
                    w,
                )
                .1,
            );
            change = change.merge(
                axis_drag_f32_styled_drag(
                    ui,
                    theme,
                    "Y",
                    theme.elevated,
                    true,
                    &mut r[1],
                    speed,
                    w,
                )
                .1,
            );
        });
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = gap;
            change = change.merge(
                axis_drag_f32_styled_drag(
                    ui,
                    theme,
                    "W",
                    theme.elevated,
                    true,
                    &mut r[2],
                    speed,
                    w,
                )
                .1,
            );
            change = change.merge(
                axis_drag_f32_styled_drag(
                    ui,
                    theme,
                    "H",
                    theme.elevated,
                    true,
                    &mut r[3],
                    speed,
                    w,
                )
                .1,
            );
        });
    });
    change
}

/// Unity-style 2x2 `Rect` field (`X`/`Y` on row 1, `W`/`H` on row 2) with uniform subtle neutral tags.
pub fn rect_editor(ui: &mut Ui, theme: &Theme, r: &mut [f32; 4], speed: f64) -> bool {
    rect_editor_drag(ui, theme, r, speed).changed
}

/// Unity-style 2-component `Vector2Int` field returning drag lifecycle for Undo coalescing.
pub fn vec2_int_editor_drag(ui: &mut Ui, theme: &Theme, v: &mut [i32; 2]) -> DragChange {
    let avail = ui.available_width().max(1.0);
    let gap = 4.0;
    let w = ((avail - gap) / 2.0).floor().max(32.0);
    let mut change = DragChange::default();
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = gap;
        change =
            change.merge(axis_drag_i32_drag(ui, theme, "X", theme.sem_x, false, &mut v[0], w).1);
        change =
            change.merge(axis_drag_i32_drag(ui, theme, "Y", theme.sem_y, false, &mut v[1], w).1);
    });
    change
}

/// Unity-style 2-component `Vector2Int` field with X red, Y green tags.
pub fn vec2_int_editor(ui: &mut Ui, theme: &Theme, v: &mut [i32; 2]) -> bool {
    vec2_int_editor_drag(ui, theme, v).changed
}

/// Unity-style 3-component `Vector3Int` field returning drag lifecycle for Undo coalescing.
pub fn vec3_int_editor_drag(ui: &mut Ui, theme: &Theme, v: &mut [i32; 3]) -> DragChange {
    let avail = ui.available_width().max(1.0);
    let gap = 4.0;
    let w = ((avail - gap * 2.0) / 3.0).floor().max(32.0);
    let mut change = DragChange::default();
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = gap;
        change =
            change.merge(axis_drag_i32_drag(ui, theme, "X", theme.sem_x, false, &mut v[0], w).1);
        change =
            change.merge(axis_drag_i32_drag(ui, theme, "Y", theme.sem_y, false, &mut v[1], w).1);
        change =
            change.merge(axis_drag_i32_drag(ui, theme, "Z", theme.sem_z, false, &mut v[2], w).1);
    });
    change
}

/// Unity-style 3-component `Vector3Int` field with X red, Y green, Z blue tags.
pub fn vec3_int_editor(ui: &mut Ui, theme: &Theme, v: &mut [i32; 3]) -> bool {
    vec3_int_editor_drag(ui, theme, v).changed
}

/// Unity-style 2x2 `RectInt` field returning drag lifecycle for Undo coalescing.
pub fn rect_int_editor_drag(ui: &mut Ui, theme: &Theme, r: &mut [i32; 4]) -> DragChange {
    let avail = ui.available_width().max(1.0);
    let gap = 4.0;
    let w = ((avail - gap) / 2.0).floor().max(32.0);
    let mut change = DragChange::default();
    ui.vertical(|ui| {
        ui.spacing_mut().item_spacing.y = 3.0;
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = gap;
            change = change
                .merge(axis_drag_i32_drag(ui, theme, "X", theme.elevated, true, &mut r[0], w).1);
            change = change
                .merge(axis_drag_i32_drag(ui, theme, "Y", theme.elevated, true, &mut r[1], w).1);
        });
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = gap;
            change = change
                .merge(axis_drag_i32_drag(ui, theme, "W", theme.elevated, true, &mut r[2], w).1);
            change = change
                .merge(axis_drag_i32_drag(ui, theme, "H", theme.elevated, true, &mut r[3], w).1);
        });
    });
    change
}

/// Unity-style 2x2 `RectInt` field (`X`/`Y` on row 1, `W`/`H` on row 2) with uniform subtle neutral tags.
pub fn rect_int_editor(ui: &mut Ui, theme: &Theme, r: &mut [i32; 4]) -> bool {
    rect_int_editor_drag(ui, theme, r).changed
}

fn property_columns(width: f32) -> (f32, f32, f32) {
    // Narrow transform inspectors still need room for all three numeric fields.
    if width < 310. {
        let label = (width * 0.32 + 4.).round().max(82.).min(width - 68.);
        return (label, width - label - 2., 2.);
    }
    let gap = 8.;
    let label = (width * 0.4).round().clamp(82., 224.).min(width - 76.);
    (label, width - label - gap, gap)
}

/// Unity-style 2-column Inspector property row with optional Prefab Override blue bar, bold label,
/// and custom hover tooltip (from Unity's `[Tooltip("...")]` attribute).
pub fn property_row_with_tooltip(
    ui: &mut Ui,
    theme: &Theme,
    label: &str,
    tooltip: Option<&str>,
    is_overridden: bool,
    add_value: impl FnOnce(&mut Ui),
) {
    let row_start = ui.cursor().min;
    let avail_w = ui.available_width().max(120.0);
    let (label_w, val_w, gap) = property_columns(avail_w);

    let hover_tip = tooltip.filter(|t| !t.is_empty()).unwrap_or(label);
    let resp = ui.horizontal_top(|ui| {
        ui.set_max_width(avail_w);
        ui.spacing_mut().interact_size.y = FIELD_HEIGHT;
        ui.spacing_mut().item_spacing.x = gap;
        ui.allocate_ui_with_layout(
            vec2(label_w, FIELD_HEIGHT),
            egui::Layout::left_to_right(egui::Align::Center),
            |ui| {
                ui.set_width(label_w);
                let lbl_text = if is_overridden {
                    egui::RichText::new(label)
                        .size(12.)
                        .strong()
                        .color(theme.text)
                } else {
                    egui::RichText::new(label)
                        .size(LABEL_FONT)
                        .color(theme.text_2)
                };
                ui.add(egui::Label::new(lbl_text).truncate())
                    .on_hover_text(hover_tip);
            },
        );
        ui.allocate_ui_with_layout(
            vec2(val_w, FIELD_HEIGHT),
            egui::Layout::left_to_right(egui::Align::Center),
            |ui| {
                ui.set_min_width(val_w);
                ui.set_max_width(val_w);
                add_value(ui);
            },
        );
    });
    if is_overridden {
        let bar = Rect::from_min_max(
            pos2(row_start.x - 6.0, resp.response.rect.top() + 1.0),
            pos2(row_start.x - 3.5, resp.response.rect.bottom() - 1.0),
        );
        ui.painter()
            .rect_filled(bar, CornerRadius::same(1), theme.sem_override);
    }
}

/// Unity-style 2-column Inspector property row whose label supports horizontal drag-scrubbing
/// for `f32` fields (`Shift` = 5x fast, `Alt`/`Ctrl` = 0.1x fine) returning the label's `DragChange`.
#[allow(clippy::too_many_arguments)]
pub fn property_row_scrub_f32(
    ui: &mut Ui,
    theme: &Theme,
    label: &str,
    tooltip: Option<&str>,
    is_overridden: bool,
    value: &mut f32,
    speed: f64,
    add_value: impl FnOnce(&mut Ui, &mut f32) -> DragChange,
) -> DragChange {
    let row_start = ui.cursor().min;
    let avail_w = ui.available_width().max(120.0);
    let (label_w, val_w, gap) = property_columns(avail_w);

    let hover_tip = tooltip.filter(|t| !t.is_empty()).unwrap_or(label);
    let mut label_drag = DragChange::default();
    let mut value_drag = DragChange::default();

    let resp = ui.horizontal_top(|ui| {
        ui.set_max_width(avail_w);
        ui.spacing_mut().interact_size.y = FIELD_HEIGHT;
        ui.spacing_mut().item_spacing.x = gap;
        ui.allocate_ui_with_layout(
            vec2(label_w, FIELD_HEIGHT),
            egui::Layout::left_to_right(egui::Align::Center),
            |ui| {
                ui.set_width(label_w);
                let lbl_text = if is_overridden {
                    egui::RichText::new(label)
                        .size(12.)
                        .strong()
                        .color(theme.text)
                } else {
                    egui::RichText::new(label)
                        .size(LABEL_FONT)
                        .color(theme.text_2)
                };
                let lbl_resp = ui
                    .add(egui::Label::new(lbl_text).truncate().sense(Sense::drag()))
                    .on_hover_text(hover_tip);
                if lbl_resp.hovered() || lbl_resp.dragged() {
                    ui.ctx().set_cursor_icon(egui::CursorIcon::ResizeHorizontal);
                }
                if lbl_resp.dragged() {
                    let dx = lbl_resp.drag_delta().x;
                    if dx.abs() > 0.0 {
                        let mult = drag_scrub_speed_multiplier(ui.input(|i| i.modifiers));
                        *value += (dx as f64 * speed * mult) as f32;
                        label_drag.changed = true;
                    }
                    label_drag.dragging = true;
                }
                if lbl_resp.drag_stopped() {
                    label_drag.stopped = true;
                }
            },
        );
        ui.allocate_ui_with_layout(
            vec2(val_w, FIELD_HEIGHT),
            egui::Layout::left_to_right(egui::Align::Center),
            |ui| {
                ui.set_min_width(val_w);
                ui.set_max_width(val_w);
                value_drag = add_value(ui, value);
            },
        );
    });
    if is_overridden {
        let bar = Rect::from_min_max(
            pos2(row_start.x - 6.0, resp.response.rect.top() + 1.0),
            pos2(row_start.x - 3.5, resp.response.rect.bottom() - 1.0),
        );
        ui.painter()
            .rect_filled(bar, CornerRadius::same(1), theme.sem_override);
    }
    label_drag.merge(value_drag)
}

/// Unity-style 2-column Inspector property row whose label supports horizontal drag-scrubbing
/// for `i64` fields (`Shift` = 5x fast, `Alt`/`Ctrl` = 0.1x fine) returning the label's `DragChange`.
#[allow(clippy::too_many_arguments)]
pub fn property_row_scrub_i64(
    ui: &mut Ui,
    theme: &Theme,
    label: &str,
    tooltip: Option<&str>,
    is_overridden: bool,
    value: &mut i64,
    speed: f64,
    add_value: impl FnOnce(&mut Ui, &mut i64) -> DragChange,
) -> DragChange {
    let row_start = ui.cursor().min;
    let avail_w = ui.available_width().max(120.0);
    let (label_w, val_w, gap) = property_columns(avail_w);

    let hover_tip = tooltip.filter(|t| !t.is_empty()).unwrap_or(label);
    let mut label_drag = DragChange::default();
    let mut value_drag = DragChange::default();

    let resp = ui.horizontal_top(|ui| {
        ui.set_max_width(avail_w);
        ui.spacing_mut().interact_size.y = FIELD_HEIGHT;
        ui.spacing_mut().item_spacing.x = gap;
        ui.allocate_ui_with_layout(
            vec2(label_w, FIELD_HEIGHT),
            egui::Layout::left_to_right(egui::Align::Center),
            |ui| {
                ui.set_width(label_w);
                let lbl_text = if is_overridden {
                    egui::RichText::new(label)
                        .size(12.)
                        .strong()
                        .color(theme.text)
                } else {
                    egui::RichText::new(label)
                        .size(LABEL_FONT)
                        .color(theme.text_2)
                };
                let lbl_resp = ui
                    .add(egui::Label::new(lbl_text).truncate().sense(Sense::drag()))
                    .on_hover_text(hover_tip);
                let accum_id = lbl_resp.id.with("lbl_scrub_i64");
                if lbl_resp.hovered() || lbl_resp.dragged() {
                    ui.ctx().set_cursor_icon(egui::CursorIcon::ResizeHorizontal);
                }
                if lbl_resp.dragged() {
                    let mult = drag_scrub_speed_multiplier(ui.input(|i| i.modifiers));
                    let mut accum = ui.data_mut(|d| d.get_temp::<f64>(accum_id).unwrap_or(0.0));
                    accum += lbl_resp.drag_delta().x as f64 * (speed * 0.25) * mult;
                    let step = accum.trunc() as i64;
                    if step != 0 {
                        *value = value.saturating_add(step);
                        accum -= step as f64;
                        label_drag.changed = true;
                    }
                    ui.data_mut(|d| d.insert_temp(accum_id, accum));
                    label_drag.dragging = true;
                } else {
                    ui.data_mut(|d| d.remove::<f64>(accum_id));
                }
                if lbl_resp.drag_stopped() {
                    label_drag.stopped = true;
                }
            },
        );
        ui.allocate_ui_with_layout(
            vec2(val_w, FIELD_HEIGHT),
            egui::Layout::left_to_right(egui::Align::Center),
            |ui| {
                ui.set_min_width(val_w);
                ui.set_max_width(val_w);
                value_drag = add_value(ui, value);
            },
        );
    });
    if is_overridden {
        let bar = Rect::from_min_max(
            pos2(row_start.x - 6.0, resp.response.rect.top() + 1.0),
            pos2(row_start.x - 3.5, resp.response.rect.bottom() - 1.0),
        );
        ui.painter()
            .rect_filled(bar, CornerRadius::same(1), theme.sem_override);
    }
    label_drag.merge(value_drag)
}

/// Unity-style 2-column Inspector property row with optional Prefab Override blue bar & bold label.
/// Strictly clamps label and value widths to prevent horizontal overflow or left-side label clipping.
pub fn property_row(
    ui: &mut Ui,
    theme: &Theme,
    label: &str,
    is_overridden: bool,
    add_value: impl FnOnce(&mut Ui),
) {
    property_row_with_tooltip(ui, theme, label, None, is_overridden, add_value);
}

/// Unity-style Color swatch with bottom alpha bar and optional HDR badge.
pub fn color_swatch_button(ui: &mut Ui, theme: &Theme, rgba: [f32; 4], hdr: bool) -> Response {
    let w = ui.available_width().max(32.0);
    let (rect, resp) = ui.allocate_exact_size(vec2(w, 22.0), Sense::click());
    if ui.is_rect_visible(rect) {
        let top = Rect::from_min_max(rect.min, pos2(rect.max.x, rect.max.y - 4.0));
        let alpha_bar = Rect::from_min_max(pos2(rect.min.x, rect.max.y - 4.0), rect.max);
        let rgb = Color32::from_rgb(
            (rgba[0].clamp(0.0, 1.0) * 255.0).round() as u8,
            (rgba[1].clamp(0.0, 1.0) * 255.0).round() as u8,
            (rgba[2].clamp(0.0, 1.0) * 255.0).round() as u8,
        );
        ui.painter().rect_filled(
            top,
            CornerRadius {
                nw: 4,
                ne: 4,
                sw: 0,
                se: 0,
            },
            rgb,
        );
        ui.painter().rect_filled(
            alpha_bar,
            CornerRadius {
                nw: 0,
                ne: 0,
                sw: 4,
                se: 4,
            },
            Color32::from_gray(32),
        );
        let alpha_w = alpha_bar.width() * rgba[3].clamp(0.0, 1.0);
        ui.painter().rect_filled(
            Rect::from_min_size(alpha_bar.min, vec2(alpha_w, alpha_bar.height())),
            CornerRadius {
                nw: 0,
                ne: 0,
                sw: 4,
                se: 0,
            },
            Color32::WHITE,
        );
        if hdr {
            let luma = 0.299 * rgba[0] + 0.587 * rgba[1] + 0.114 * rgba[2];
            let fg = if luma > 0.55 {
                Color32::BLACK
            } else {
                Color32::WHITE
            };
            ui.painter().text(
                pos2(top.right() - 5.0, top.center().y),
                Align2::RIGHT_CENTER,
                "HDR",
                FontId::monospace(9.0),
                fg,
            );
        }
        ui.painter().rect_stroke(
            rect,
            CornerRadius::same(4),
            Stroke::new(
                1.0,
                if resp.hovered() {
                    theme.text_2
                } else {
                    theme.border_strong
                },
            ),
            egui::StrokeKind::Inside,
        );
    }
    resp
}

/// Renders an AnimationCurve preview box with keyframes.
pub fn curve_preview(ui: &mut Ui, theme: &Theme, keys: &[(f32, f32)], height: f32) -> Response {
    let w = ui.available_width().max(32.0);
    let (rect, resp) = ui.allocate_exact_size(vec2(w, height), Sense::click());
    if ui.is_rect_visible(rect) {
        ui.painter().rect(
            rect,
            CornerRadius::same(4),
            theme.input,
            Stroke::new(1.0, theme.border),
            egui::StrokeKind::Inside,
        );
        let inner = rect.shrink2(vec2(5.0, 4.0));
        ui.painter().line_segment(
            [
                pos2(inner.left(), inner.center().y),
                pos2(inner.right(), inner.center().y),
            ],
            Stroke::new(0.8, theme.border_subtle),
        );
        if keys.len() >= 2 {
            let mut min_t = f32::INFINITY;
            let mut max_t = f32::NEG_INFINITY;
            let mut min_v = f32::INFINITY;
            let mut max_v = f32::NEG_INFINITY;
            for &(t, v) in keys {
                min_t = min_t.min(t);
                max_t = max_t.max(t);
                min_v = min_v.min(v);
                max_v = max_v.max(v);
            }
            let dt = (max_t - min_t).max(1e-4);
            let dv = (max_v - min_v).max(1e-4);
            let pts: Vec<Pos2> = keys
                .iter()
                .map(|&(t, v)| {
                    let nx = (t - min_t) / dt;
                    let ny = 1.0 - (v - min_v) / dv;
                    pos2(
                        inner.left() + nx * inner.width(),
                        inner.top() + ny * inner.height(),
                    )
                })
                .collect();
            ui.painter().add(egui::Shape::line(
                pts.clone(),
                Stroke::new(1.8, theme.sem_y),
            ));
            for p in pts {
                ui.painter().circle_filled(p, 2.5, theme.text);
            }
        }
    }
    resp
}

/// Renders a horizontal color Gradient preview bar.
pub fn gradient_preview(
    ui: &mut Ui,
    theme: &Theme,
    stops: &[(f32, [f32; 4])],
    height: f32,
) -> Response {
    let w = ui.available_width().max(32.0);
    let (rect, resp) = ui.allocate_exact_size(vec2(w, height), Sense::click());
    if ui.is_rect_visible(rect) {
        let steps = 24usize;
        let sw = rect.width() / steps as f32;
        for i in 0..steps {
            let t = (i as f32 + 0.5) / steps as f32;
            let col = sample_gradient(stops, t);
            let seg = Rect::from_min_size(
                pos2(rect.left() + i as f32 * sw, rect.top()),
                vec2(sw + 0.5, rect.height()),
            );
            ui.painter().rect_filled(seg, CornerRadius::ZERO, col);
        }
        ui.painter().rect_stroke(
            rect,
            CornerRadius::same(4),
            Stroke::new(1.0, theme.border_strong),
            egui::StrokeKind::Inside,
        );
    }
    resp
}

fn sample_gradient(stops: &[(f32, [f32; 4])], t: f32) -> Color32 {
    if stops.is_empty() {
        return Color32::GRAY;
    }
    if stops.len() == 1 || t <= stops[0].0 {
        return rgba_to_c32(stops[0].1);
    }
    for w in stops.windows(2) {
        let (t0, c0) = w[0];
        let (t1, c1) = w[1];
        if t <= t1 {
            let f = if (t1 - t0).abs() < 1e-5 {
                0.0
            } else {
                ((t - t0) / (t1 - t0)).clamp(0.0, 1.0)
            };
            return rgba_to_c32([
                c0[0] + (c1[0] - c0[0]) * f,
                c0[1] + (c1[1] - c0[1]) * f,
                c0[2] + (c1[2] - c0[2]) * f,
                1.0,
            ]);
        }
    }
    rgba_to_c32(stops.last().unwrap().1)
}

fn rgba_to_c32(c: [f32; 4]) -> Color32 {
    Color32::from_rgb(
        (c[0].clamp(0.0, 1.0) * 255.0).round() as u8,
        (c[1].clamp(0.0, 1.0) * 255.0).round() as u8,
        (c[2].clamp(0.0, 1.0) * 255.0).round() as u8,
    )
}

/// Compact pill badge (used for Console counts, status tags, and prefab overrides).
pub fn pill_badge(
    ui: &mut Ui,
    bg: Color32,
    fg: Color32,
    border: Color32,
    text: &str,
    active: bool,
) -> Response {
    icon_badge(ui, bg, fg, border, None, text, active)
}

pub(crate) fn icon_badge(
    ui: &mut Ui,
    bg: Color32,
    fg: Color32,
    border: Color32,
    icon: Option<IconKind>,
    text: &str,
    active: bool,
) -> Response {
    let eff_bg = if active { bg } else { Color32::TRANSPARENT };
    let eff_fg = if active {
        fg
    } else {
        Color32::from_rgba_unmultiplied(fg.r(), fg.g(), fg.b(), 188)
    };
    let galley = ui
        .painter()
        .layout_no_wrap(text.to_string(), FontId::monospace(11.), eff_fg);
    let extra = if icon.is_some() { 18. } else { 0. };
    let (rect, resp) =
        ui.allocate_exact_size(vec2(galley.size().x + 14.0 + extra, 22.0), Sense::click());
    if ui.is_rect_visible(rect) {
        ui.painter().rect(
            rect,
            CornerRadius::same(5),
            eff_bg,
            Stroke::new(
                1.0,
                if active {
                    border
                } else {
                    Color32::from_rgba_unmultiplied(border.r(), border.g(), border.b(), 70)
                },
            ),
            egui::StrokeKind::Inside,
        );
        if let Some(kind) = icon {
            paint_icon(
                ui.painter(),
                Rect::from_center_size(rect.left_center() + vec2(13., 0.), vec2(14., 14.)),
                kind,
                eff_fg,
            );
        }
        ui.painter().text(
            rect.center() + vec2(extra * 0.5, 0.),
            Align2::CENTER_CENTER,
            text,
            FontId::monospace(11.),
            eff_fg,
        );
    }
    resp
}

/// Picks the best vector icon & semantic tint for a Unity asset type / extension.
pub fn asset_icon_and_color(
    asset_type: &str,
    path: &str,
    is_folder: bool,
    theme: &Theme,
) -> (IconKind, Color32) {
    if is_folder {
        return (IconKind::Folder, theme.text_2);
    }
    let lower_path = path.to_ascii_lowercase();
    let lower_type = asset_type.to_ascii_lowercase();
    if lower_path.ends_with(".prefab") || lower_type.contains("prefab") {
        (IconKind::Prefab, theme.sem_prefab)
    } else if lower_path.ends_with(".unity") || lower_type.contains("sceneasset") {
        (IconKind::Scene, theme.text)
    } else if lower_path.ends_with(".cs") || lower_type.contains("monoscript") {
        (IconKind::Script, theme.text_2)
    } else if lower_path.ends_with(".mat") || lower_type.contains("material") {
        (IconKind::Material, theme.text)
    } else if lower_path.ends_with(".png")
        || lower_path.ends_with(".jpg")
        || lower_path.ends_with(".jpeg")
        || lower_path.ends_with(".tga")
        || lower_path.ends_with(".psd")
        || lower_path.ends_with(".exr")
        || lower_type.contains("texture")
        || lower_type.contains("sprite")
    {
        (IconKind::Texture, Color32::from_rgb(0x38, 0xBD, 0xF8))
    } else if lower_path.ends_with(".wav")
        || lower_path.ends_with(".ogg")
        || lower_path.ends_with(".mp3")
        || lower_type.contains("audioclip")
    {
        (IconKind::Audio, theme.sem_warn)
    } else if lower_path.ends_with(".shader")
        || lower_path.ends_with(".hlsl")
        || lower_path.ends_with(".compute")
        || lower_type.contains("shader")
    {
        (IconKind::Shader, theme.text_3)
    } else if lower_path.ends_with(".fbx")
        || lower_path.ends_with(".obj")
        || lower_path.ends_with(".glb")
        || lower_path.ends_with(".gltf")
        || lower_type.contains("mesh")
    {
        (IconKind::Mesh, theme.sem_y)
    } else if lower_path.ends_with(".anim") || lower_type.contains("animationclip") {
        (IconKind::Animation, theme.sem_prefab)
    } else if lower_path.ends_with(".controller") || lower_type.contains("animatorcontroller") {
        (IconKind::Animator, theme.sem_warn)
    } else {
        (IconKind::Asset, theme.text_2)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn inspector_value_columns_share_edges_and_row_height() {
        let theme = Theme::default();
        for scale in [1., 2.] {
            for width in [220., 240., 321., 480.] {
                let ctx = egui::Context::default();
                ctx.set_pixels_per_point(scale);
                theme.apply_to_egui(&ctx);
                let mut value = false;
                let mut hit = false;
                let mut check = Rect::NOTHING;
                for down in [None, Some(true), Some(false)] {
                    let mut input = egui::RawInput::default();
                    if let Some(pressed) = down {
                        let pos = check.center();
                        input.events.push(egui::Event::PointerMoved(pos));
                        input.events.push(egui::Event::PointerButton {
                            pos,
                            button: egui::PointerButton::Primary,
                            pressed,
                            modifiers: egui::Modifiers::NONE,
                        });
                    }
                    let mut output = ctx.run_ui(input, |ui| {
                        ui.set_width(width);
                        ui.spacing_mut().item_spacing.y = 5.;
                        property_row(ui, &theme, "Position", false, |ui| {
                            vec3_editor(ui, &theme, &mut [-4.25, 0., -5.75], 0.05);
                        });
                        property_row(ui, &theme, "Controller", false, |ui| {
                            object_field(ui, &theme, ui.available_width(), "Asset", false, true);
                        });
                        property_row(ui, &theme, "Apply Root Motion", false, |ui| {
                            let response = ui.checkbox(&mut value, "");
                            check = response.rect;
                            hit |= response.changed();
                        });
                        property_row(ui, &theme, "Mass", false, |ui| {
                            scalar_drag_f32(ui, &theme, &mut 1., 0.05, 4);
                        });
                    });
                    output.textures_delta.clear();
                    let fields: Vec<_> = output
                        .shapes
                        .iter()
                        .filter_map(|shape| match &shape.shape {
                            egui::Shape::Rect(r)
                                if r.fill == theme.input && r.rect.height() == 22. =>
                            {
                                Some(r.rect)
                            }
                            _ => None,
                        })
                        .collect();
                    assert_eq!(fields.len(), 5, "{fields:?}");
                    assert!(check.width() <= 22.);
                    for number in ["-4.25", "-5.75"] {
                        let (end, clip) = output
                            .shapes
                            .iter()
                            .find_map(|shape| match &shape.shape {
                                egui::Shape::Text(t) if t.galley.text() == number => {
                                    Some((t.pos.x + t.galley.size().x, shape.clip_rect.right()))
                                }
                                _ => None,
                            })
                            .expect("numeric value");
                        assert!(
                            end <= clip + 0.5,
                            "{width}pt at {scale}x: {number} ends at {end}, clipped at {clip}"
                        );
                    }
                    let row = fields[3];
                    let asset_left = output
                        .shapes
                        .iter()
                        .find_map(|shape| match &shape.shape {
                            egui::Shape::Text(t) if t.galley.text() == "Asset" => Some(t.pos.x),
                            _ => None,
                        })
                        .unwrap();
                    assert!((asset_left - row.left() - 8.).abs() <= 1. / scale);
                    for (i, rect) in [fields[0].union(fields[2]), row, check, fields[4]]
                        .iter()
                        .enumerate()
                    {
                        assert!(
                            (rect.left() - row.left()).abs() <= 1. / scale
                                && (i == 2 || (rect.right() - row.right()).abs() <= 1. / scale),
                            "{fields:?}"
                        );
                        assert!(
                            (rect.center().y - fields[0].center().y - i as f32 * 27.).abs()
                                <= 1. / scale,
                            "{fields:?}"
                        );
                    }
                }
                assert!(hit && value);
            }
        }
    }

    #[test]
    fn search_hint_and_query_share_the_magnifier_centerline() {
        let theme = Theme::default();
        for scale in [1., 2.] {
            let ctx = egui::Context::default();
            ctx.set_pixels_per_point(scale);
            for query in ["", "Player"] {
                let mut text = query.to_owned();
                let mut output = ctx.run_ui(egui::RawInput::default(), |ui| {
                    ui.set_width(190.);
                    search_field(ui, &theme, &mut text, "Search Hierarchy");
                });
                output.textures_delta.clear();
                let mut icon_y = None;
                let mut text_y = None;
                for shape in &output.shapes {
                    match &shape.shape {
                        egui::Shape::Mesh(m) if icon_y.is_none() && m.vertices.len() == 4 => {
                            icon_y = Some(m.calc_bounds().center().y);
                        }
                        egui::Shape::Text(t) if !t.galley.text().is_empty() => {
                            text_y = Some(t.pos.y + t.galley.size().y * 0.5);
                        }
                        _ => {}
                    }
                }
                assert!(
                    (icon_y.unwrap() - text_y.unwrap()).abs() <= 1. / scale,
                    "scale {scale}, query {query}, {icon_y:?}, {text_y:?}"
                );
            }
        }
    }

    #[test]
    fn object_picker_stays_inside_narrow_fields_and_accepts_clicks() {
        let theme = Theme::default();
        for (name, missing, assigned) in [
            ("None (Transform)", false, false),
            ("Missing (Material)", true, true),
            ("Very long object reference (AudioClip)", false, true),
        ] {
            let ctx = egui::Context::default();
            let mut clicked = false;
            let mut rect = Rect::NOTHING;
            for down in [None, Some(true), Some(false)] {
                let mut input = egui::RawInput::default();
                if let Some(pressed) = down {
                    let pos = rect.right_center() - vec2(11., 0.);
                    input.events.push(egui::Event::PointerMoved(pos));
                    input.events.push(egui::Event::PointerButton {
                        pos,
                        button: egui::PointerButton::Primary,
                        pressed,
                        modifiers: egui::Modifiers::NONE,
                    });
                }
                let mut output = ctx.run_ui(input, |ui| {
                    ui.horizontal(|ui| {
                        let response = object_field(ui, &theme, 60., name, missing, assigned);
                        rect = response.rect;
                        clicked |= response.clicked();
                    });
                });
                output.textures_delta.clear();
                assert_eq!(rect.width(), 60.);
                assert!(output.shapes.iter().any(|s| matches!(&s.shape,egui::Shape::Mesh(m) if m.vertices.len()==4 && m.vertices.iter().all(|v| rect.contains(v.pos) && v.pos.x>=rect.right()-22.))));
            }
            assert!(clicked);
        }
    }
}
