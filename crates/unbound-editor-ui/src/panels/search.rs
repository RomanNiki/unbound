//! Unity Quick Search (`Cmd/Ctrl+K` floating centered modal AND dockable `Search` tab)
//! searching simultaneously across Hierarchy GameObjects, Project Assets, dynamic `[MenuItem]`
//! commands, and Standard Editor Windows with filter chips and Up/Down/Enter/Escape navigation.

use crate::{
    bridge::{EditorBridge, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    layout::EditorTab,
    state::{EditorState, GameObjectNode},
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{
    Align2, Color32, Context, CornerRadius, FontId, Id, Key, Margin, Order, Rect, Sense, Shadow,
    Stroke, Ui, pos2, vec2,
};

const FILTER_CHIPS: &[&str] = &["All", "Hierarchy", "Assets", "Files", "Menus", "Windows"];
const MAX_RESULTS: usize = 100;
const RESULT_ROW_H: f32 = 34.0;

#[derive(Clone)]
enum SearchTarget {
    GameObject {
        id: String,
    },
    Asset {
        path: String,
        parent_folder: String,
        is_folder: bool,
    },
    MenuItem {
        path: String,
    },
    Window {
        tab: EditorTab,
    },
}

#[derive(Clone)]
struct SearchResult {
    title: String,
    subtitle: String,
    category: &'static str,
    icon: IconKind,
    icon_color: Color32,
    score: i32,
    target: SearchTarget,
}

pub(crate) struct SearchCache {
    filter: String,
    query: String,
    rows: std::sync::Arc<Vec<SearchResult>>,
}

/// Dockable `Search` panel tab.
pub fn show_panel(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();
    let input_id = ui.scope_id().with("search_panel_input");
    let allow_kb = !state.quick_search_open && ui.memory(|m| m.has_focus(input_id));

    egui::Frame::NONE
        .fill(theme.panel)
        .inner_margin(Margin::same(8))
        .show(ui, |ui| {
            render_search_body(ui, &theme, state, bridge, input_id, false, allow_kb);
        });
}

/// Floating centered Quick Search modal triggered by `Cmd/Ctrl+K`.
pub fn show_modal(ctx: &Context, state: &mut EditorState, bridge: &EditorBridge) {
    if !state.quick_search_open {
        return;
    }

    let theme = state.theme.clone();
    let screen = ctx.content_rect();

    // Dimmed click-to-dismiss backdrop.
    let mut close_requested = false;
    egui::Area::new(Id::NULL.with("quick_search_backdrop"))
        .order(Order::Foreground)
        .fixed_pos(screen.min)
        .show(ctx, |ui| {
            let (rect, resp) = ui.allocate_exact_size(screen.size(), Sense::click());
            ui.painter().rect_filled(
                rect,
                CornerRadius::ZERO,
                Color32::from_black_alpha(if theme.dark_mode { 135 } else { 70 }),
            );
            if resp.clicked() {
                close_requested = true;
            }
        });

    let modal_w = (screen.width() - 40.0).clamp(320.0, 580.0);
    let input_id = Id::NULL.with("quick_search_modal_input");

    egui::Area::new(Id::NULL.with("quick_search_modal"))
        .order(Order::Tooltip)
        .anchor(Align2::CENTER_TOP, vec2(0.0, 68.0))
        .show(ctx, |ui| {
            egui::Frame::NONE
                .fill(theme.elevated)
                .stroke(Stroke::new(1.0, theme.border_strong))
                .corner_radius(CornerRadius::same(8))
                .shadow(Shadow {
                    offset: [0, 12],
                    blur: 28,
                    spread: 0,
                    color: Color32::from_black_alpha(if theme.dark_mode { 165 } else { 65 }),
                })
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    ui.set_width(modal_w);
                    if render_search_body(ui, &theme, state, bridge, input_id, true, true) {
                        close_requested = true;
                    }
                });
        });

    if close_requested {
        state.quick_search_open = false;
    }
}

/// Shared search UI used by both the floating modal and the dockable `Search` tab.
/// Returns `true` when the modal should close (Escape pressed or item executed).
fn render_search_body(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    input_id: Id,
    is_modal: bool,
    allow_keyboard: bool,
) -> bool {
    let mut should_close = false;

    let field = widgets::search_input(
        ui,
        theme,
        &mut state.quick_search_query,
        "Search objects, assets, commands and windows",
        input_id,
    );
    if is_modal && !field.has_focus() {
        field.request_focus();
    }
    if field.changed() {
        state.quick_search_selected_idx = 0;
    }

    ui.add_space(6.0);

    // 2. Filter Chips (`All`, `Hierarchy`, `Assets`, `Menus`, `Windows`)
    let results = match &state.search_cache {
        Some(cache)
            if cache.filter == state.quick_search_filter
                && cache.query == state.quick_search_query =>
        {
            cache.rows.clone()
        }
        _ => {
            let rows = std::sync::Arc::new(build_results(state, theme));
            state.search_cache = Some(SearchCache {
                filter: state.quick_search_filter.clone(),
                query: state.quick_search_query.clone(),
                rows: rows.clone(),
            });
            rows
        }
    };
    ui.horizontal_wrapped(|ui| {
        ui.spacing_mut().item_spacing = vec2(4.0, 4.0);
        for &chip in FILTER_CHIPS {
            let active = state.quick_search_filter == chip
                || (chip == "All" && state.quick_search_filter.is_empty());
            if filter_chip(ui, theme, chip, active).clicked() {
                state.quick_search_filter = chip.to_string();
                state.quick_search_selected_idx = 0;
            }
        }
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            let count_txt = if results.len() == 1 {
                "1 result".to_string()
            } else {
                format!("{} results", results.len())
            };
            ui.label(
                egui::RichText::new(count_txt)
                    .size(10.5)
                    .color(theme.text_3),
            );
        });
    });

    ui.add_space(6.0);

    // Clamp selected index
    if results.is_empty() {
        state.quick_search_selected_idx = 0;
    } else if state.quick_search_selected_idx >= results.len() {
        state.quick_search_selected_idx = results.len() - 1;
    }

    // 3. Keyboard Navigation (Up / Down / Enter / Escape)
    let mut execute_idx: Option<usize> = None;
    let mut kb_moved = false;
    if allow_keyboard {
        let (up, down, enter, esc) = ui.input(|i| {
            (
                i.key_pressed(Key::ArrowUp),
                i.key_pressed(Key::ArrowDown),
                i.key_pressed(Key::Enter),
                i.key_pressed(Key::Escape),
            )
        });
        if esc {
            if is_modal {
                should_close = true;
            } else {
                state.quick_search_query.clear();
                state.quick_search_selected_idx = 0;
            }
        } else if !results.is_empty() {
            if down {
                state.quick_search_selected_idx =
                    (state.quick_search_selected_idx + 1) % results.len();
                kb_moved = true;
            } else if up {
                state.quick_search_selected_idx = if state.quick_search_selected_idx == 0 {
                    results.len() - 1
                } else {
                    state.quick_search_selected_idx - 1
                };
                kb_moved = true;
            } else if enter {
                execute_idx = Some(state.quick_search_selected_idx);
            }
        }
    }

    // 4. Scrollable Results List
    let max_list_h = if is_modal {
        360.0
    } else {
        (ui.available_height() - 24.0).max(120.0)
    };
    egui::ScrollArea::vertical()
        .id_salt(if is_modal {
            "quick_search_modal_scroll"
        } else {
            "quick_search_panel_scroll"
        })
        .max_height(max_list_h)
        .auto_shrink([false, is_modal])
        .show(ui, |ui| {
            ui.spacing_mut().item_spacing.y = 2.0;
            if results.is_empty() {
                ui.add_space(18.0);
                ui.vertical_centered(|ui| {
                    ui.label(
                        egui::RichText::new("No matching results")
                            .size(11.5)
                            .color(theme.text_3),
                    );
                });
                ui.add_space(18.0);
            } else {
                for (idx, item) in results.iter().enumerate() {
                    let is_selected = idx == state.quick_search_selected_idx;
                    let resp = paint_result_row(ui, theme, item, is_selected);
                    if is_selected && kb_moved {
                        resp.scroll_to_me(Some(egui::Align::Center));
                    }
                    if resp.clicked() {
                        state.quick_search_selected_idx = idx;
                        execute_idx = Some(idx);
                    }
                }
            }
        });

    // 5. Footer Hints
    ui.add_space(6.0);
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = 10.0;
        let hint_text = if is_modal {
            "Up/Down Navigate  |  Enter Open  |  Esc Close"
        } else {
            "Up/Down Navigate  |  Enter Open"
        };
        ui.label(
            egui::RichText::new(hint_text)
                .size(10.0)
                .color(theme.text_3),
        );
    });

    if let Some(idx) = execute_idx
        && let Some(item) = results.get(idx)
    {
        execute_target(&item.target, state, bridge);
        if is_modal {
            should_close = true;
        }
    }

    should_close
}

fn filter_chip(ui: &mut Ui, theme: &Theme, label: &str, active: bool) -> egui::Response {
    let fg = if active { theme.text } else { theme.text_2 };
    let galley = ui
        .painter()
        .layout_no_wrap(label.to_string(), FontId::proportional(10.5), fg);
    let (rect, resp) = ui.allocate_exact_size(vec2(galley.size().x + 14.0, 20.0), Sense::click());
    if ui.is_rect_visible(rect) {
        let fill = if active {
            theme.sem_prefab_bg
        } else if resp.hovered() {
            theme.hover
        } else {
            theme.input
        };
        let border = if active {
            theme.sem_prefab
        } else {
            theme.border
        };
        ui.painter().rect(
            rect,
            CornerRadius::same(10),
            fill,
            Stroke::new(1.0, border),
            egui::StrokeKind::Inside,
        );
        ui.painter().text(
            rect.center(),
            Align2::CENTER_CENTER,
            label,
            FontId::proportional(10.5),
            if active { theme.sem_prefab } else { fg },
        );
    }
    resp
}

fn paint_result_row(
    ui: &mut Ui,
    theme: &Theme,
    item: &SearchResult,
    is_selected: bool,
) -> egui::Response {
    let avail_w = ui.available_width().max(1.0);
    let (rect, resp) = ui.allocate_exact_size(vec2(avail_w, RESULT_ROW_H), Sense::click());
    if ui.is_rect_visible(rect) {
        let painter = ui.painter();
        let radius = theme.small_radius();
        if is_selected {
            painter.rect(
                rect,
                radius,
                theme.selected_strong,
                Stroke::new(1.0, theme.sem_prefab),
                egui::StrokeKind::Inside,
            );
        } else if resp.hovered() {
            painter.rect_filled(rect, radius, theme.hover);
        }

        // Category icon
        let icon_rect =
            Rect::from_center_size(pos2(rect.left() + 16.0, rect.center().y), vec2(14.0, 14.0));
        widgets::paint_icon(painter, icon_rect, item.icon, item.icon_color);

        // Right category badge
        let cat_galley = painter.layout_no_wrap(
            item.category.to_string(),
            FontId::proportional(9.5),
            theme.text_3,
        );
        let badge_w = cat_galley.size().x + 10.0;
        let badge_rect = Rect::from_center_size(
            pos2(rect.right() - badge_w * 0.5 - 8.0, rect.center().y),
            vec2(badge_w, 16.0),
        );
        painter.rect(
            badge_rect,
            CornerRadius::same(4),
            theme.input,
            Stroke::new(1.0, theme.border),
            egui::StrokeKind::Inside,
        );
        painter.galley(
            pos2(
                badge_rect.center().x - cat_galley.size().x * 0.5,
                badge_rect.center().y - cat_galley.size().y * 0.5,
            ),
            cat_galley,
            theme.text_3,
        );

        // Title + subtitle
        let text_left = icon_rect.right() + 9.0;
        let text_right = (badge_rect.left() - 8.0).max(text_left + 24.0);
        let text_clip = Rect::from_min_max(
            pos2(text_left, rect.top() + 2.0),
            pos2(text_right, rect.bottom() - 2.0),
        );
        let title_col = if is_selected { theme.text } else { theme.text };
        let title_galley =
            painter.layout_no_wrap(item.title.clone(), FontId::proportional(11.5), title_col);
        painter.with_clip_rect(text_clip).galley(
            pos2(text_left, rect.top() + 3.0),
            title_galley,
            title_col,
        );

        let sub_galley = painter.layout_no_wrap(
            item.subtitle.clone(),
            FontId::proportional(10.0),
            theme.text_3,
        );
        painter.with_clip_rect(text_clip).galley(
            pos2(text_left, rect.top() + 18.0),
            sub_galley,
            theme.text_3,
        );
    }
    resp
}

fn build_results(state: &EditorState, theme: &Theme) -> Vec<SearchResult> {
    let query = state.quick_search_query.trim().to_lowercase();
    let filter = if state.quick_search_filter.is_empty() {
        "All"
    } else {
        state.quick_search_filter.as_str()
    };

    let want_hierarchy = filter == "All" || filter == "Hierarchy";
    let want_assets = matches!(filter, "All" | "Assets" | "Files");
    let want_menus = filter == "All" || filter == "Menus";
    let want_windows = filter == "All" || filter == "Windows";

    let mut results: Vec<SearchResult> = Vec::with_capacity(64);

    if want_hierarchy {
        for node in state.all_gameobjects_flat() {
            if let Some(score) = score_match(&query, &node.name, &node.path, 4) {
                let (icon, icon_color) = hierarchy_icon(node, theme);
                let subtitle = if node.path.is_empty() {
                    node.name.clone()
                } else {
                    node.path.clone()
                };
                results.push(SearchResult {
                    title: node.name.clone(),
                    subtitle,
                    category: "Hierarchy",
                    icon,
                    icon_color,
                    score,
                    target: SearchTarget::GameObject {
                        id: node.id.clone(),
                    },
                });
            }
        }
    }

    if want_assets {
        for asset in &state.assets {
            if asset.is_folder && (query.is_empty() || filter == "Files") {
                continue;
            }
            if let Some(score) = score_match(&query, &asset.name, &asset.path, 3) {
                let (icon, icon_color) = widgets::asset_icon_and_color(
                    &asset.asset_type,
                    &asset.path,
                    asset.is_folder,
                    theme,
                );
                results.push(SearchResult {
                    title: asset.name.clone(),
                    subtitle: asset.path.clone(),
                    category: "Assets",
                    icon,
                    icon_color,
                    score,
                    target: SearchTarget::Asset {
                        path: asset.path.clone(),
                        parent_folder: asset.parent_folder.clone(),
                        is_folder: asset.is_folder,
                    },
                });
            }
        }
    }

    if want_menus {
        for item in &state.dynamic_menus {
            if !item.enabled {
                continue;
            }
            let title = item.path.rsplit('/').next().unwrap_or(&item.path);
            if let Some(score) = score_match(&query, title, &item.path, 2) {
                results.push(SearchResult {
                    title: title.to_string(),
                    subtitle: item.path.clone(),
                    category: "Menus",
                    icon: IconKind::Play,
                    icon_color: theme.sem_ok,
                    score,
                    target: SearchTarget::MenuItem {
                        path: item.path.clone(),
                    },
                });
            }
        }
    }

    if want_windows {
        for (tab, group, icon) in standard_editor_windows() {
            let title = tab.title();
            let subtitle = format!("Window / {group}");
            if let Some(score) = score_match(&query, &title, &subtitle, 5) {
                results.push(SearchResult {
                    title,
                    subtitle,
                    category: "Windows",
                    icon,
                    icon_color: theme.text_2,
                    score,
                    target: SearchTarget::Window { tab },
                });
            }
        }
    }

    results.sort_by(|a, b| {
        b.score.cmp(&a.score).then_with(|| {
            a.title
                .to_ascii_lowercase()
                .cmp(&b.title.to_ascii_lowercase())
        })
    });
    if results.len() > MAX_RESULTS {
        results.truncate(MAX_RESULTS);
    }
    results
}

fn score_match(query: &str, title: &str, subtitle: &str, base_priority: i32) -> Option<i32> {
    if query.is_empty() {
        return Some(base_priority * 10);
    }
    let tl = title.to_lowercase();
    if tl == query {
        return Some(1000 + base_priority);
    }
    if tl.starts_with(query) {
        return Some(800 + base_priority - (tl.len().min(60) as i32));
    }
    if let Some(pos) = tl.find(query) {
        return Some(600 + base_priority - (pos.min(60) as i32));
    }
    let sl = subtitle.to_lowercase();
    if let Some(pos) = sl.find(query) {
        return Some(400 + base_priority - (pos.min(80) as i32));
    }
    if is_subsequence(query, &tl) {
        return Some(250 + base_priority - (tl.len().min(60) as i32));
    }
    if is_subsequence(query, &sl) {
        return Some(150 + base_priority - (sl.len().min(80) as i32));
    }
    None
}

fn is_subsequence(needle: &str, haystack: &str) -> bool {
    let mut hay_chars = haystack.chars();
    for nc in needle.chars() {
        if !hay_chars.any(|hc| hc == nc) {
            return false;
        }
    }
    true
}

fn hierarchy_icon(node: &GameObjectNode, theme: &Theme) -> (IconKind, Color32) {
    if node.is_prefab_instance {
        return (IconKind::Prefab, theme.sem_prefab);
    }
    for comp in &node.components {
        match comp.short_name.as_str() {
            "Camera" => return (IconKind::Camera, theme.text_2),
            "Light" => return (IconKind::Light, theme.sem_warn),
            _ => {}
        }
    }
    (IconKind::Cube, theme.text_2)
}

fn standard_editor_windows() -> Vec<(EditorTab, &'static str, IconKind)> {
    vec![
        (EditorTab::Hierarchy, "General", IconKind::Cube),
        (EditorTab::Scene, "General", IconKind::Grid),
        (EditorTab::Game, "General", IconKind::Play),
        (EditorTab::Inspector, "General", IconKind::Info),
        (EditorTab::Project, "General", IconKind::Folder),
        (EditorTab::Console, "General", IconKind::Warning),
        (EditorTab::Search, "General", IconKind::Search),
        (EditorTab::Lighting, "Rendering", IconKind::Light),
        (EditorTab::LightExplorer, "Rendering", IconKind::Light),
        (EditorTab::OcclusionCulling, "Rendering", IconKind::Layers),
        (EditorTab::FrameDebugger, "Analysis", IconKind::Camera),
        (EditorTab::Animation, "Animation", IconKind::Animation),
        (EditorTab::Animator, "Animation", IconKind::Animator),
        (
            EditorTab::AnimatorParameter,
            "Animation",
            IconKind::Animator,
        ),
        (EditorTab::AudioMixer, "Audio", IconKind::Audio),
        (EditorTab::Navigation, "AI", IconKind::Gizmo),
        (EditorTab::Profiler, "Analysis", IconKind::Settings),
        (EditorTab::PhysicsDebugger, "Analysis", IconKind::Gizmo),
        (EditorTab::ProjectSettings, "Edit", IconKind::Settings),
        (EditorTab::BuildSettings, "File", IconKind::Build),
        (EditorTab::Progress, "General", IconKind::Progress),
        (EditorTab::PackageManager, "Window", IconKind::Asset),
        (EditorTab::SceneValidator, "Tools", IconKind::Warning),
        (EditorTab::Preferences, "Edit", IconKind::Settings),
        (EditorTab::ShortcutsManager, "Edit", IconKind::Settings),
    ]
}

fn execute_target(target: &SearchTarget, state: &mut EditorState, bridge: &EditorBridge) {
    match target {
        SearchTarget::GameObject { id } => {
            state.selected_ids = vec![id.clone()];
            state.active_selection_id = Some(id.clone());
            state.selected_asset_path = None;
            state.inspector_dirty = true;
            bridge.send_command(
                NativeGuiCommand::EditorSelectionSet {
                    clear: false,
                    ids: vec![id.clone()],
                    active_id: None,
                },
                "Quick Search Select",
                RefreshFlags::new(false, true, false),
            );
            bridge.send_command(
                NativeGuiCommand::EditorCameraFocus {
                    target_id: Some(id.clone()),
                },
                "Quick Search Focus",
                RefreshFlags::NONE,
            );
        }
        SearchTarget::Asset {
            path,
            parent_folder,
            is_folder,
        } => {
            if *is_folder {
                state.project_current_folder = path.clone();
                state.open_tab(EditorTab::Project);
                return;
            }
            if !parent_folder.is_empty() {
                state.project_current_folder = parent_folder.clone();
            }
            state.selected_asset_path = Some(path.clone());
            let had_go = !state.selected_ids.is_empty() || state.active_selection_id.is_some();
            state.selected_ids.clear();
            state.active_selection_id = None;
            state.inspector_dirty = true;
            if had_go {
                bridge.send_command(
                    NativeGuiCommand::EditorSelectionSet {
                        clear: true,
                        ids: Vec::new(),
                        active_id: None,
                    },
                    "Select Asset",
                    RefreshFlags::new(false, true, false),
                );
            }

            let lower = path.to_ascii_lowercase();
            if lower.ends_with(".unity") {
                bridge.send_command(
                    NativeGuiCommand::SceneOpen {
                        path: path.clone(),
                        mode: "Single".into(),
                    },
                    "Open Scene",
                    RefreshFlags::new(true, true, false),
                );
            } else if lower.ends_with(".prefab") {
                crate::app::request_prefab_stage_exit(
                    state,
                    bridge,
                    crate::state::PrefabStageExitAction::OpenPrefab {
                        asset_path: path.clone(),
                        opened_from_instance_id: None,
                        mode: 1,
                    },
                );
            } else if lower.ends_with(".anim") {
                state.animation_clip_path = path.clone();
                bridge.request_native(NativeGuiRequest::AnimationClipGet { path: path.clone() });
                state.open_tab(EditorTab::Animation);
            } else if lower.ends_with(".controller") {
                state.animator_controller_path = path.clone();
                bridge.request_native(NativeGuiRequest::AnimatorControllerInspect {
                    path: path.clone(),
                });
                state.open_tab(EditorTab::Animator);
            } else {
                state.open_tab(EditorTab::Inspector);
            }
        }
        SearchTarget::MenuItem { path } => {
            bridge.send_command(
                NativeGuiCommand::MenuExecute { path: path.clone() },
                format!("Menu: {path}"),
                RefreshFlags::new(true, true, true),
            );
            state.toast(format!("Executed {path}"));
        }
        SearchTarget::Window { tab } => {
            state.open_tab(tab.clone());
        }
    }
}
