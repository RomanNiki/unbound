//! One horizontal frame transform shared by all module plots and pointer scrubbing.
use crate::{
    bridge::{EditorBridge, NativeGuiRequest},
    state::{EditorState, ProfilerSample as Sample},
    theme::Theme,
};
use egui::{Align2, Color32, FontId, Margin, Rect, RichText, Sense, Stroke, Ui, pos2, vec2};
use std::collections::VecDeque;

#[derive(Clone, Copy)]
struct Series {
    label: &'static str,
    color: Color32,
    value: fn(&Sample) -> f32,
}

macro_rules! series {
    ($label:literal,$color:expr,$field:ident) => {
        Series {
            label: $label,
            color: $color,
            value: |s| s.$field as f32,
        }
    };
}
const GREEN: Color32 = Color32::from_rgb(104, 190, 124);
const BLUE: Color32 = Color32::from_rgb(98, 165, 233);
const ORANGE: Color32 = Color32::from_rgb(234, 160, 81);
const MAUVE: Color32 = Color32::from_rgb(196, 137, 221);
const YELLOW: Color32 = Color32::from_rgb(230, 197, 98);
const CYAN: Color32 = Color32::from_rgb(98, 196, 204);
const PINK: Color32 = Color32::from_rgb(222, 127, 149);
const GREY: Color32 = Color32::from_rgb(137, 149, 161);
pub(crate) const CAPACITY: usize = 240;
const CPU: &[Series] = &[
    series!("Rendering", GREEN, rendering_ms),
    series!("Scripts", BLUE, scripts_ms),
    series!("Physics", ORANGE, physics_ms),
    series!("Animation", MAUVE, animation_ms),
    series!("Audio", YELLOW, audio_ms),
    series!("UI", CYAN, canvas_ui_ms),
    series!("Editor UI", PINK, ui_ms),
    series!("Wait", GREY, wait_ms),
];

struct Module(&'static str, &'static str, &'static [Series]);
const MODULES: [Module; 10] = [
    Module("CPU Usage", "ms", CPU),
    Module("GPU Usage", "ms", &[]),
    Module(
        "Rendering",
        "",
        &[
            series!("Draw Calls", GREEN, draw_calls),
            series!("Batches", BLUE, batches),
            series!("SetPass Calls", MAUVE, set_pass_calls),
        ],
    ),
    Module(
        "Memory",
        "MB",
        &[
            series!("Managed Heap", GREEN, memory_mb),
            series!("Native", BLUE, native_memory_mb),
            series!("GC Reserved", MAUVE, gc_reserved_mb),
        ],
    ),
    Module(
        "Audio",
        "",
        &[
            series!("Active", YELLOW, active_sources),
            series!("Playing", GREEN, playing_sources),
        ],
    ),
    Module("Physics", "", &[series!("Rigidbodies", ORANGE, bodies)]),
    Module(
        "Physics (2D)",
        "",
        &[series!("Rigidbodies", CYAN, bodies_2d)],
    ),
    Module("UI", "ms", &[CPU[5], CPU[6]]),
    Module("UI Details", "", &[]),
    Module("Global Illumination", "", &[]),
];

#[derive(Default)]
pub(crate) struct View {
    pub clear_on_play: bool,
    hidden: u16,
    off: [u8; 10],
    module: usize,
    hierarchy: bool,
    sort: Option<bool>,
    search: String,
}

const UNSUPPORTED: &str = "The local capture provides frame counters and phase durations only.";
fn unavailable(ui: &mut Ui, name: &str) {
    ui.add_enabled(false, egui::Button::new(name).frame(false))
        .on_disabled_hover_text(UNSUPPORTED);
}

pub fn show_profiler(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = &state.theme;
    let view = &mut state.profiler_view;
    let history = &mut state.profiler_history;
    let selected = &mut state.profiler_selected_idx;
    egui::Frame::NONE
        .fill(theme.chrome)
        .inner_margin(Margin::symmetric(6, 4))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal_wrapped(|ui| {
                ui.spacing_mut().item_spacing.x = 4.;
                ui.menu_button("Profiler Modules", |ui| {
                    for (i, m) in MODULES.iter().enumerate() {
                        let mut visible = view.hidden & (1 << i) == 0;
                        if ui
                            .add_enabled(i != view.module, egui::Checkbox::new(&mut visible, m.0))
                            .changed()
                        {
                            view.hidden ^= 1 << i;
                        }
                    }
                    if ui.button("Show All").clicked() {
                        view.hidden = 0;
                    }
                });
                ui.menu_button("Attach to Player", |ui| {
                    ui.label("Local Editor");
                    ui.weak("External player attachment is unavailable.");
                    if ui.button("Sample").clicked() {
                        bridge.request_native(NativeGuiRequest::RuntimeStats);
                    }
                });
                ui.label(if state.status.is_playing {
                    "Play Mode"
                } else {
                    "Edit Mode"
                })
                .on_hover_text("Follows the local Editor mode");
                ui.separator();
                let color = if state.profiler_recording {
                    theme.sem_err
                } else {
                    theme.text_2
                };
                ui.toggle_value(
                    &mut state.profiler_recording,
                    RichText::new("● Record").color(color),
                );
                if ui.button("Clear").clicked() {
                    history.clear();
                    *selected = None;
                }
                ui.checkbox(&mut view.clear_on_play, "Clear on Play");
                ui.checkbox(&mut state.profiler_deep_profile, "Deep Profile")
                    .on_hover_text("Collect subsystem CPU phase timings");
                unavailable(ui, "Call Stacks");
                ui.separator();
                let n = history.len();
                let i = selected.unwrap_or(n.saturating_sub(1));
                if ui
                    .add_enabled(i > 0, egui::Button::new("‹"))
                    .on_hover_text("Previous frame")
                    .clicked()
                {
                    *selected = Some(i - 1);
                }
                if ui
                    .add_enabled(i + 1 < n, egui::Button::new("›"))
                    .on_hover_text("Next frame")
                    .clicked()
                {
                    *selected = Some(i + 1);
                }
                if ui.button("Current").clicked() {
                    *selected = None;
                }
                ui.monospace(format!(
                    "Frame {} / {n}",
                    if n == 0 {
                        0
                    } else {
                        selected.unwrap_or(n - 1) + 1
                    }
                ));
                unavailable(ui, "Load");
                unavailable(ui, "Save");
            });
        });
    let h = ui.available_height().max(1.);
    egui::Panel::top(ui.scope_id().with("module_plots"))
        .resizable(true)
        .default_size(h * 0.56)
        .size_range(h * 0.23..=h * 0.78)
        .frame(egui::Frame::NONE.fill(theme.bg))
        .show(ui, |ui| {
            egui::ScrollArea::vertical()
                .id_salt("modules")
                .auto_shrink([false, false])
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 0.;
                    let rail = if ui.available_width() < 500. {
                        138.
                    } else {
                        246.
                    };
                    for (i, module) in MODULES.iter().enumerate() {
                        if view.hidden & (1 << i) != 0 {
                            continue;
                        }
                        let active = view.module == i;
                        let columns = if rail > 200. { 2 } else { 1 };
                        let rows = if active {
                            module.2.len().div_ceil(columns)
                        } else {
                            0
                        };
                        let height = if active && i == 0 {
                            142.0_f32.max(30. + rows as f32 * 21.)
                        } else {
                            27. + rows as f32 * 21.
                        };
                        let (line, _) = ui.allocate_exact_size(
                            vec2(ui.available_width(), height),
                            Sense::hover(),
                        );
                        if !ui.is_rect_visible(line) {
                            continue;
                        }
                        let (labels, plot) =
                            line.split_left_right_at_x((line.left() + rail).min(line.right() - 1.));
                        let header = labels.with_max_y(labels.top() + 26.);
                        let r =
                            ui.interact(header, ui.scope_id().with(("module", i)), Sense::click());
                        if r.clicked() {
                            view.module = i;
                        }
                        let p = ui.painter();
                        p.rect_filled(
                            labels,
                            0,
                            if active {
                                theme.panel_alt
                            } else if r.hovered() {
                                theme.elevated
                            } else {
                                theme.panel
                            },
                        );
                        if active {
                            p.rect_filled(
                                labels.with_max_x(labels.left() + 2.),
                                0,
                                theme.sem_prefab,
                            );
                        }
                        let fg = if module.2.is_empty() {
                            theme.text_3
                        } else {
                            theme.text
                        };
                        p.text(
                            header.left_center() + vec2(6., 0.),
                            Align2::LEFT_CENTER,
                            if active { "⌄" } else { "›" },
                            FontId::proportional(13.),
                            fg,
                        );
                        p.text(
                            header.left_center() + vec2(20., 0.),
                            Align2::LEFT_CENTER,
                            module.0,
                            FontId::proportional(12.),
                            fg,
                        );
                        if active {
                            for (j, s) in module.2.iter().enumerate() {
                                let w = labels.width() / columns as f32;
                                let item = Rect::from_min_size(
                                    labels.min
                                        + vec2(
                                            (j % columns) as f32 * w,
                                            26. + (j / columns) as f32 * 21.,
                                        ),
                                    vec2(w, 21.),
                                );
                                let response = ui.interact(
                                    item,
                                    ui.scope_id().with(("legend", i, j)),
                                    Sense::click(),
                                );
                                if response.clicked() {
                                    view.off[i] ^= 1 << j;
                                }
                                let on = view.off[i] & (1 << j) == 0;
                                let check = Rect::from_center_size(
                                    item.left_center() + vec2(15., 0.),
                                    vec2(12., 12.),
                                );
                                p.rect(
                                    check,
                                    2,
                                    if on { s.color } else { theme.input },
                                    Stroke::new(1., s.color),
                                    egui::StrokeKind::Inside,
                                );
                                if on {
                                    let c = check.center();
                                    let stroke = Stroke::new(1.5, Color32::BLACK);
                                    p.line_segment([c - vec2(3., 0.), c + vec2(-1., 2.)], stroke);
                                    p.line_segment([c + vec2(-1., 2.), c + vec2(3., -2.)], stroke);
                                }
                                p.text(
                                    item.left_center() + vec2(26., 0.),
                                    Align2::LEFT_CENTER,
                                    s.label,
                                    FontId::proportional(11.5),
                                    if on { theme.text_2 } else { theme.text_3 },
                                );
                            }
                        }
                        if !module.2.is_empty() && !history.is_empty() {
                            let r = ui.interact(
                                plot,
                                ui.scope_id().with(("scrub", i)),
                                Sense::click_and_drag(),
                            );
                            if (r.clicked() || r.dragged() || r.drag_started())
                                && let Some(pos) = r.interact_pointer_pos()
                            {
                                *selected = Some(
                                    ((pos.x - plot.left()) / plot.width()
                                        * (history.len() - 1) as f32)
                                        .round()
                                        .clamp(0., (history.len() - 1) as f32)
                                        as usize,
                                );
                            }
                            graph(
                                &p.with_clip_rect(plot),
                                plot,
                                theme,
                                history,
                                selected.unwrap_or(history.len() - 1),
                                i,
                                view.off[i],
                            );
                        } else if active || module.2.is_empty() {
                            p.with_clip_rect(plot).text(
                                plot.left_center() + vec2(10., 0.),
                                Align2::LEFT_CENTER,
                                if module.2.is_empty() {
                                    "Unavailable in local capture"
                                } else {
                                    "No samples recorded"
                                },
                                FontId::proportional(12.),
                                theme.text_3,
                            );
                        }
                        p.hline(
                            line.x_range(),
                            line.bottom() - 0.5,
                            Stroke::new(1., theme.border_subtle),
                        );
                    }
                });
        });
    details(ui, theme, view, history, selected);
}

fn graph(
    p: &egui::Painter,
    rect: Rect,
    t: &Theme,
    history: &VecDeque<Sample>,
    current: usize,
    index: usize,
    off: u8,
) {
    let n = history.len();
    let module = &MODULES[index];
    let cpu = index == 0;
    let mut peak = if cpu { 36. } else { 1.0_f32 };
    let mut levels = [0.0_f32; CAPACITY];
    for (j, series) in module.2.iter().enumerate() {
        if off & (1 << j) != 0 {
            continue;
        }
        for (k, s) in history.iter().enumerate() {
            let v = (series.value)(s).max(0.);
            levels[k] = if cpu { levels[k] + v } else { v };
            peak = peak.max(levels[k] * 1.08);
        }
    }
    let x = |k: usize| rect.left() + rect.width() * k as f32 / (n.max(2) - 1) as f32;
    let y = |v: f32| rect.bottom() - 2. - (rect.height() - 4.) * v / peak;
    for i in 1..12 {
        p.vline(
            rect.left() + rect.width() * i as f32 / 12.,
            rect.y_range(),
            Stroke::new(1., t.border_subtle),
        );
    }
    levels.fill(0.);
    for (j, series) in module.2.iter().enumerate() {
        if off & (1 << j) != 0 {
            continue;
        }
        let mut mesh = egui::Mesh::default();
        let mut path = Vec::new();
        if cpu {
            mesh.reserve_vertices(n.max(2) * 2);
            mesh.reserve_triangles((n.max(2) - 1) * 2);
        } else {
            path.reserve(n.max(2));
        }
        for k in 0..n.max(2) {
            let v = (series.value)(&history[k.min(n - 1)]).max(0.);
            if cpu {
                let base = levels[k];
                levels[k] += v;
                for val in [base, levels[k]] {
                    mesh.colored_vertex(pos2(x(k), y(val)), series.color);
                }
                if k > 0 {
                    let a = (k * 2) as u32;
                    mesh.add_triangle(a - 2, a - 1, a);
                    mesh.add_triangle(a - 1, a, a + 1);
                }
            } else {
                path.push(pos2(x(k), y(v)));
            }
        }
        if cpu {
            p.add(egui::Shape::mesh(mesh));
        } else {
            p.add(egui::Shape::line(path, Stroke::new(1.25, series.color)));
        }
    }
    if cpu {
        for (ms, label) in [(16.667, "60 FPS / 16.6 ms"), (33.333, "30 FPS / 33.3 ms")] {
            let at = y(ms);
            p.hline(rect.x_range(), at, Stroke::new(1., t.border_strong));
            if rect.height() > 70. && rect.width() > 232. && peak < 160. {
                p.text(
                    pos2(rect.left() + 6., at + 1.),
                    Align2::LEFT_TOP,
                    label,
                    FontId::monospace(11.),
                    t.text_2,
                );
            }
        }
    }
    let cursor = x(current).clamp(rect.left(), rect.right());
    p.vline(cursor, rect.y_range(), Stroke::new(1.5, t.text));
    if rect.width() > 210. && off != u8::MAX {
        let sample = &history[current];
        let readout = if cpu {
            format!("{:.2} ms", sample.frame_ms)
        } else if let Some((_, series)) = module
            .2
            .iter()
            .enumerate()
            .find(|(j, _)| off & (1 << j) == 0)
        {
            let v = (series.value)(sample);
            if module.1.is_empty() {
                format!("{v:.0} {}", series.label)
            } else {
                format!("{v:.2} {}", module.1)
            }
        } else {
            return;
        };
        let left = if cursor + 146. > rect.right() {
            cursor - 141.
        } else {
            cursor + 4.
        };
        let tag = Rect::from_min_size(pos2(left, rect.top() + 4.), vec2(137., 17.));
        p.rect_filled(tag, 2, t.bg.gamma_multiply(0.9));
        p.text(
            tag.left_center() + vec2(4., 0.),
            Align2::LEFT_CENTER,
            readout,
            FontId::monospace(11.),
            t.text,
        );
    }
}

fn details(
    ui: &mut Ui,
    t: &Theme,
    view: &mut View,
    history: &VecDeque<Sample>,
    selected: &mut Option<usize>,
) {
    let module = &MODULES[view.module];
    egui::Frame::NONE
        .fill(t.chrome)
        .inner_margin(Margin::symmetric(8, 4))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal_wrapped(|ui| {
                ui.selectable_value(&mut view.hierarchy, false, "Timeline");
                ui.selectable_value(&mut view.hierarchy, true, "Hierarchy");
                unavailable(ui, "Raw Hierarchy");
                ui.separator();
                let mut live = selected.is_none();
                if ui
                    .add_enabled(!history.is_empty(), egui::Checkbox::new(&mut live, "Live"))
                    .changed()
                {
                    *selected = if live {
                        None
                    } else {
                        history.len().checked_sub(1)
                    };
                }
                unavailable(ui, "Collapse EditorLoop");
                ui.add(
                    egui::TextEdit::singleline(&mut view.search)
                        .desired_width(160.)
                        .hint_text("Search samples"),
                );
            });
        });
    egui::ScrollArea::both().id_salt("frame_details").auto_shrink([false,false]).show(ui,|ui|{
        egui::Frame::NONE.inner_margin(Margin::symmetric(10,6)).show(ui,|ui|{
            ui.set_min_width(ui.available_width().max(420.));
            let Some(sample)=history.get(selected.unwrap_or(history.len().saturating_sub(1))) else {
                ui.weak("No frame selected. Enable Record to collect local samples.");
                return
            };
            if module.2.is_empty(){ui.weak(UNSUPPORTED);return}
            let cpu=view.module==0;
            ui.horizontal(|ui|{
                ui.strong(if cpu {"CPU Frame Breakdown"}else{module.0});
                ui.monospace(format!("{:.2} ms   {:.1} FPS",sample.frame_ms,sample.fps));
            });
            let mut order=[0usize;8];
            for (i,id) in order.iter_mut().enumerate(){*id=i;}
            let order=&mut order[..module.2.len()];
            let peak=module.2.iter().map(|s|(s.value)(sample)).fold(if cpu {sample.frame_ms}else{0.},f32::max).max(0.001);
            let time=module.1=="ms";
            if view.hierarchy {
                ui.horizontal(|ui|{
                    ui.add_sized([168.,22.],egui::Label::new("Overview"));
                    if ui.button(if time {"Time ms"}else{"Value"}).clicked(){view.sort=Some(!view.sort.unwrap_or(false));}
                    if cpu {ui.label("Total");}
                });
                if let Some(desc)=view.sort {
                    order.sort_unstable_by(|a,b|{
                        let v=|i:usize|(module.2[i].value)(sample);
                        let cmp=v(*a).total_cmp(&v(*b));
                        if desc {cmp.reverse()}else{cmp}
                    });
                }
            }else{
                let (r,_)=ui.allocate_exact_size(vec2(ui.available_width(),22.),Sense::hover());
                let axis=r.with_min_x(r.left()+138.).with_max_x(r.right()-90.);
                for tick in 0..=4 {
                    let f=tick as f32/4.;
                    let align=if tick==0 {Align2::LEFT_CENTER}else if tick==4 {Align2::RIGHT_CENTER}else{Align2::CENTER_CENTER};
                    ui.painter().text(pos2(axis.left()+axis.width()*f,r.center().y),align,format!("{:.1}",peak*f),FontId::monospace(11.),t.text_3);
                }
            }
            let query=view.search.trim().as_bytes();
            let mut shown=0;
            for &i in order.iter() {
                let s=&module.2[i];
                if !query.is_empty() && !s.label.as_bytes().windows(query.len()).any(|w|w.eq_ignore_ascii_case(query)){continue}
                let value=(s.value)(sample);
                let (r,_)=ui.allocate_exact_size(vec2(ui.available_width(),22.),Sense::hover());
                let p=ui.painter();
                if shown%2==0 {p.rect_filled(r,0,t.panel_alt);}
                shown+=1;
                p.rect_filled(Rect::from_center_size(r.left_center()+vec2(9.,0.),vec2(9.,9.)),2,s.color);
                p.text(r.left_center()+vec2(24.,0.),Align2::LEFT_CENTER,s.label,FontId::proportional(12.),t.text_2);
                let number=if module.1.is_empty(){format!("{value:.0}")}else{format!("{value:.2} {}",module.1)};
                if view.hierarchy {
                    p.text(r.left_center()+vec2(235.,0.),Align2::RIGHT_CENTER,number,FontId::monospace(12.),t.text);
                    if cpu && sample.frame_ms>0. {p.text(r.left_center()+vec2(304.,0.),Align2::RIGHT_CENTER,format!("{:.1}%",value/sample.frame_ms*100.),FontId::monospace(12.),t.text_2);}
                }else {
                    let bar=r.with_min_x(r.left()+138.).with_max_x(r.right()-90.).shrink2(vec2(0.,5.));
                    for tick in 0..=4 {p.vline(bar.left()+bar.width()*tick as f32/4.,r.y_range(),Stroke::new(1.,t.border));}
                    if value>0. {p.rect_filled(bar.with_max_x(bar.left()+bar.width()*(value/peak).min(1.)),2,s.color);}
                    p.text(r.right_center()-vec2(4.,0.),Align2::RIGHT_CENTER,number,FontId::monospace(12.),t.text);
                }
            }
            if shown==0 {ui.weak("No matching samples");}
            ui.separator();
            match view.module {
                0=>{ui.monospace(format!("Render Thread  {:.2} ms     GC Alloc  {} B",sample.render_thread_ms,sample.gc_alloc_bytes));ui.weak("Phase durations only. Thread markers and call counts are unavailable.");}
                2=>{ui.monospace(format!("Triangles  {}     Vertices  {}",sample.triangles,sample.vertices));}
                3=>{ui.monospace(format!("GC Alloc  {} B     Collections  {:?}",sample.gc_alloc_bytes,sample.collections));}
                _=>{}
            }
            ui.monospace(format!("Frame count  {}     GameObjects  {}     Cameras  {}",sample.frame_count,sample.objects,sample.cameras));
        });
    });
}
