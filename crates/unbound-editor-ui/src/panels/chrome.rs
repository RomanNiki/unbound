//! Editor window chrome: top Menu Bar (with dynamic `[MenuItem]` mounting),
//! primary Toolbar (Tools, Play/Pause/Step, Quick Search, Layout, Theme),
//! and clean Unity-style bottom Status Bar.

use crate::{
    bridge::{EditorBridge, EditorCameraPatch, NativeGuiCommand, RefreshFlags},
    layout::{EditorDockLayout, EditorTab, LayoutPreset},
    shortcuts,
    state::{AssetEntry, DynamicMenuItem, EditorState, EditorTool},
    theme::ThemePreset,
    widgets::{self, IconKind},
};
use egui::{Color32, CornerRadius, Id, Margin, RichText, Sense, Stroke, Ui, vec2};
use std::{collections::BTreeMap, time::Duration};
use unbound_mcp::{ConsoleLevel, SessionPhase};

const BUILTIN_MENU_ROOTS: [&str; 7] = [
    "File",
    "Edit",
    "Assets",
    "GameObject",
    "Component",
    "Window",
    "Help",
];

/// Renders the top Editor Menu Bar (`File`, `Edit`, `Assets`, `GameObject`, `Component`,
/// `Window`, dynamic `[MenuItem]` roots, `Help`, and right-aligned active scene name).
pub fn show_menu_bar(
    ui: &mut Ui,
    state: &mut EditorState,
    layout: &mut EditorDockLayout,
    bridge: &EditorBridge,
) {
    let theme = state.theme.clone();
    let bar_fill = if state.status.is_playing {
        tint_play(theme.chrome, theme.sem_play, 0.16)
    } else {
        theme.chrome
    };

    let ctx = ui.ctx().clone();
    let shortcuts_id = Id::NULL.with("unbound_help_shortcuts_modal");
    let about_id = Id::NULL.with("unbound_help_about_modal");
    let mut show_shortcuts = ctx.data_mut(|d| d.get_temp::<bool>(shortcuts_id).unwrap_or(false));
    let mut show_about = ctx.data_mut(|d| d.get_temp::<bool>(about_id).unwrap_or(false));

    let dynamic_by_root = state.dynamic_menus_by_root.clone();

    let cmd = shortcuts::cmd_label();

    egui::Panel::top("editor_menubar")
        .show_separator_line(false)
        .exact_size(29.0)
        .frame(
            egui::Frame::NONE
                .fill(bar_fill)
                .inner_margin(Margin::symmetric(10, 0)),
        )
        .show(ui, |ui| {
            ui.horizontal_centered(|ui| {
                ui.spacing_mut().item_spacing.x = 3.;
                widgets::icon_widget(ui, 18., IconKind::Brand, theme.sem_prefab);
                ui.add_space(15.);
                ui.label(crate::theme::heading("Unbound"));
                ui.add_space(6.);
                ui.visuals_mut().widgets.inactive.weak_bg_fill = Color32::TRANSPARENT;
                ui.visuals_mut().widgets.inactive.bg_stroke = Stroke::NONE;

                // ── File ──────────────────────────────────────────────────────────────────────
                ui.menu_button("File", |ui| {
                    ui.set_min_width(210.0);
                    if ui.button("New Scene").clicked() {
                        bridge.send_command(
                            NativeGuiCommand::SceneNew {
                                setup: "DefaultGameObjects".into(),
                                mode: "Single".into(),
                            },
                            "New Scene",
                            RefreshFlags::new(true, true, false),
                        );
                        ui.close();
                    }
                    if ui.button("New Empty Scene").clicked() {
                        bridge.send_command(
                            NativeGuiCommand::SceneNew {
                                setup: "EmptyScene".into(),
                                mode: "Single".into(),
                            },
                            "New Empty Scene",
                            RefreshFlags::new(true, true, false),
                        );
                        ui.close();
                    }
                    if ui.button("Open Project / Hub...").clicked() {
                        state.reopen_launcher_requested = true;
                        state.quit_requested = true;
                        ui.close();
                    }
                    ui.separator();
                    if menu_item_shortcut(ui, "Save", &format!("{cmd}+S"), true) {
                        crate::app::trigger_save_active_stage(state, bridge);
                        ui.close();
                    }
                    if ui.button("Save All").clicked() {
                        bridge.send_command(
                            NativeGuiCommand::SceneSaveAll,
                            "Save All Scenes",
                            RefreshFlags::new(true, false, false),
                        );
                        state.toast("All scenes saved");
                        ui.close();
                    }
                    ui.separator();
                    if ui.button("Build Profiles...").clicked() {
                        layout.focus_or_open(EditorTab::BuildSettings);
                        ui.close();
                    }
                    append_dynamic_subtree(ui, &dynamic_by_root, "File", bridge);
                    ui.separator();
                    if ui.button("Exit").clicked() {
                        state.quit_requested = true;
                        ui.close();
                    }
                });

                // ── Edit ──────────────────────────────────────────────────────────────────────
                ui.menu_button("Edit", |ui| {
                    ui.set_min_width(220.0);
                    if menu_item_shortcut(ui, "Undo", &format!("{cmd}+Z"), true) {
                        bridge.send_command(
                            NativeGuiCommand::Undo { steps: 1 },
                            "Undo",
                            RefreshFlags::new(true, true, false),
                        );
                        ui.close();
                    }
                    if menu_item_shortcut(ui, "Redo", &format!("{cmd}+Shift+Z"), true) {
                        bridge.send_command(
                            NativeGuiCommand::Redo { steps: 1 },
                            "Redo",
                            RefreshFlags::new(true, true, false),
                        );
                        ui.close();
                    }
                    ui.separator();
                    let has_sel =
                        !state.selected_ids.is_empty() || state.active_selection_id.is_some();
                    if menu_item_shortcut(ui, "Cut", &format!("{cmd}+X"), has_sel) {
                        let ids = if state.selected_ids.is_empty() {
                            state.active_selection_id.clone().into_iter().collect()
                        } else {
                            state.selected_ids.clone()
                        };
                        if !ids.is_empty() {
                            state.hierarchy_clipboard_count = ids.len();
                            bridge.send_command(
                                NativeGuiCommand::GameObjectCopyPaste {
                                    action: 1,
                                    ids,
                                    target_parent_id: None,
                                    target_scene: None,
                                },
                                "Cut",
                                RefreshFlags::new(true, true, false),
                            );
                        }
                        ui.close();
                    }
                    if menu_item_shortcut(ui, "Copy", &format!("{cmd}+C"), has_sel) {
                        let ids = if state.selected_ids.is_empty() {
                            state.active_selection_id.clone().into_iter().collect()
                        } else {
                            state.selected_ids.clone()
                        };
                        if !ids.is_empty() {
                            state.hierarchy_clipboard_count = ids.len();
                            bridge.send_command(
                                NativeGuiCommand::GameObjectCopyPaste {
                                    action: 0,
                                    ids,
                                    target_parent_id: None,
                                    target_scene: None,
                                },
                                "Copy",
                                RefreshFlags::new(false, false, false),
                            );
                        }
                        ui.close();
                    }
                    if menu_item_shortcut(
                        ui,
                        "Paste",
                        &format!("{cmd}+V"),
                        state.hierarchy_clipboard_count > 0,
                    ) {
                        bridge.send_command(
                            NativeGuiCommand::GameObjectCopyPaste {
                                action: 2,
                                ids: Vec::new(),
                                target_parent_id: state.active_selection_id.clone(),
                                target_scene: None,
                            },
                            "Paste",
                            RefreshFlags::new(true, true, false),
                        );
                        ui.close();
                    }
                    if menu_item_shortcut(ui, "Duplicate", &format!("{cmd}+D"), has_sel) {
                        let ids = if state.selected_ids.is_empty() {
                            state.active_selection_id.clone().into_iter().collect()
                        } else {
                            state.selected_ids.clone()
                        };
                        if !ids.is_empty() {
                            bridge.send_command(
                                NativeGuiCommand::GameObjectCopyPaste {
                                    action: 4,
                                    ids,
                                    target_parent_id: None,
                                    target_scene: None,
                                },
                                "Duplicate",
                                RefreshFlags::new(true, true, false),
                            );
                        }
                        ui.close();
                    }
                    let delete_shortcut = if cfg!(target_os = "macos") {
                        "Cmd+Backspace"
                    } else {
                        "Del"
                    };
                    if menu_item_shortcut(
                        ui,
                        "Delete",
                        delete_shortcut,
                        !state.selected_ids.is_empty(),
                    ) {
                        for id in state.selected_ids.clone() {
                            bridge.send_command(
                                NativeGuiCommand::GameObjectDelete { id },
                                "Delete",
                                RefreshFlags::new(true, true, false),
                            );
                        }
                        ui.close();
                    }
                    ui.separator();
                    let play_label = if state.status.is_playing {
                        "Stop Play"
                    } else {
                        "Play"
                    };
                    if menu_item_shortcut(ui, play_label, &format!("{cmd}+P"), true) {
                        toggle_play(state, bridge);
                        ui.close();
                    }
                    let pause_label = if state.status.is_paused {
                        "Resume"
                    } else {
                        "Pause"
                    };
                    if menu_item_shortcut(
                        ui,
                        pause_label,
                        &format!("{cmd}+Shift+P"),
                        state.status.is_playing,
                    ) {
                        toggle_pause(state, bridge);
                        ui.close();
                    }
                    if menu_item_shortcut(
                        ui,
                        "Step",
                        &format!("{cmd}+Alt+P"),
                        state.status.is_playing,
                    ) {
                        bridge.send_command(
                            NativeGuiCommand::PlayStep { frames: 1 },
                            "Step Frame",
                            RefreshFlags::new(true, true, false),
                        );
                        ui.close();
                    }
                    ui.separator();
                    if menu_item_shortcut(ui, "Quick Search...", &format!("{cmd}+K"), true) {
                        state.quick_search_open = true;
                        state.quick_search_selected_idx = 0;
                        ui.close();
                    }
                    if ui.button("Project Settings...").clicked() {
                        layout.focus_or_open(EditorTab::ProjectSettings);
                        ui.close();
                    }
                    if ui.button("Theme Preferences...").clicked() {
                        layout.focus_or_open(EditorTab::ThemePreferences);
                        ui.close();
                    }
                    ui.menu_button("Theme", |ui| {
                        for preset in ThemePreset::ALL {
                            let active = state.theme.preset == Some(preset);
                            let label = if active {
                                format!("[x] {}", preset.display_name())
                            } else {
                                format!("   {}", preset.display_name())
                            };
                            if ui.button(label).clicked() {
                                state.set_theme_preset(preset);
                                ui.close();
                            }
                        }
                    });
                    append_dynamic_subtree(ui, &dynamic_by_root, "Edit", bridge);
                });

                // ── Assets ────────────────────────────────────────────────────────────────────
                ui.menu_button("Assets", |ui| {
                    ui.set_min_width(200.0);
                    let folder = state.project_current_folder.clone();
                    ui.menu_button("Create", |ui| {
                        if ui.button("Folder").clicked() {
                            let path = unique_asset_path(&state.assets, &folder, "New Folder", "");
                            bridge.send_command(
                                NativeGuiCommand::AssetCreate {
                                    kind: "folder".into(),
                                    path,
                                    shader: None,
                                    contents: None,
                                    type_name: None,
                                },
                                "Create Folder",
                                RefreshFlags::new(false, false, true),
                            );
                            ui.close();
                        }
                        if ui.button("C# Script").clicked() {
                            let path = unique_asset_path(
                                &state.assets,
                                &folder,
                                "NewBehaviourScript",
                                ".cs",
                            );
                            bridge.send_command(
                                NativeGuiCommand::AssetCreate {
                                    kind: "script".into(),
                                    path,
                                    shader: None,
                                    contents: None,
                                    type_name: None,
                                },
                                "Create C# Script",
                                RefreshFlags::new(false, false, true),
                            );
                            ui.close();
                        }
                        if ui.button("Material").clicked() {
                            let path =
                                unique_asset_path(&state.assets, &folder, "New Material", ".mat");
                            bridge.send_command(
                                NativeGuiCommand::AssetCreate {
                                    kind: "material".into(),
                                    path,
                                    shader: None,
                                    contents: None,
                                    type_name: None,
                                },
                                "Create Material",
                                RefreshFlags::new(false, false, true),
                            );
                            ui.close();
                        }
                        if ui.button("Scene").clicked() {
                            let path =
                                unique_asset_path(&state.assets, &folder, "New Scene", ".unity");
                            bridge.send_command(
                                NativeGuiCommand::AssetCreate {
                                    kind: "text".into(),
                                    path,
                                    shader: None,
                                    contents: Some(MINIMAL_SCENE_YAML.into()),
                                    type_name: None,
                                },
                                "Create Scene",
                                RefreshFlags::new(false, false, true),
                            );
                            ui.close();
                        }
                    });
                    ui.separator();
                    if ui.button("Refresh").clicked() {
                        bridge.send_command(
                            NativeGuiCommand::AssetRefresh,
                            "Refresh Assets",
                            RefreshFlags::new(false, false, true),
                        );
                        state.toast("Assets refreshed");
                        ui.close();
                    }
                    if ui.button("Recompile Scripts").clicked() {
                        bridge.send_command(
                            NativeGuiCommand::ScriptsCompile {
                                reload: true,
                                force: false,
                            },
                            "Recompile Scripts",
                            RefreshFlags::new(true, true, false),
                        );
                        state.toast("Compiling scripts...");
                        ui.close();
                    }
                    append_dynamic_subtree(ui, &dynamic_by_root, "Assets", bridge);
                });

                // ── GameObject ────────────────────────────────────────────────────────────────
                ui.menu_button("GameObject", |ui| {
                    ui.set_min_width(220.0);
                    let parent_id = state.active_selection_id.clone();

                    if menu_item_shortcut(ui, "Create Empty", &format!("{cmd}+Shift+N"), true) {
                        bridge.send_command(
                            NativeGuiCommand::GameObjectCreate {
                                name: "GameObject".into(),
                                primitive: None,
                                parent_id: parent_id.clone(),
                                scene: None,
                                position: None,
                                local_euler: None,
                                components: Vec::new(),
                                light_type: None,
                                select: false,
                                undo_group_name: None,
                            },
                            "Create Empty",
                            RefreshFlags::new(true, true, false),
                        );
                        ui.close();
                    }

                    ui.menu_button("3D Object", |ui| {
                        for prim in ["Cube", "Sphere", "Capsule", "Cylinder", "Plane", "Quad"] {
                            if ui.button(prim).clicked() {
                                bridge.send_command(
                                    NativeGuiCommand::GameObjectCreate {
                                        name: prim.into(),
                                        primitive: Some(prim.into()),
                                        parent_id: parent_id.clone(),
                                        scene: None,
                                        position: None,
                                        local_euler: None,
                                        components: Vec::new(),
                                        light_type: None,
                                        select: false,
                                        undo_group_name: None,
                                    },
                                    format!("Create {prim}"),
                                    RefreshFlags::new(true, true, false),
                                );
                                ui.close();
                            }
                        }
                    });

                    ui.menu_button("Light", |ui| {
                        for (label, light_type) in [
                            ("Directional Light", 1),
                            ("Point Light", 2),
                            ("Spot Light", 0),
                        ] {
                            if ui.button(label).clicked() {
                                create_light_object(
                                    bridge,
                                    label,
                                    light_type,
                                    parent_id.as_deref(),
                                );
                                ui.close();
                            }
                        }
                    });

                    if ui.button("Camera").clicked() {
                        create_object_with_components(
                            bridge,
                            "Camera",
                            &["Camera", "AudioListener"],
                            parent_id.as_deref(),
                        );
                        ui.close();
                    }
                    if ui.button("Audio Source").clicked() {
                        create_object_with_components(
                            bridge,
                            "Audio Source",
                            &["AudioSource"],
                            parent_id.as_deref(),
                        );
                        ui.close();
                    }
                    if ui.button("Particle System").clicked() {
                        create_object_with_components(
                            bridge,
                            "Particle System",
                            &["ParticleSystem"],
                            parent_id.as_deref(),
                        );
                        ui.close();
                    }

                    ui.menu_button("UI", |ui| {
                        for (label, kind) in [
                            ("Canvas", "canvas"),
                            ("Text", "text"),
                            ("Image", "image"),
                            ("Button", "button"),
                        ] {
                            if ui.button(label).clicked() {
                                bridge.send_command(
                                    NativeGuiCommand::UiCreate {
                                        kind: kind.into(),
                                        parent_id: parent_id.clone(),
                                        scene: None,
                                    },
                                    format!("Create UI {label}"),
                                    RefreshFlags::new(true, true, false),
                                );
                                ui.close();
                            }
                        }
                    });

                    ui.separator();
                    let has_sel = state.active_selection_id.is_some();
                    if ui
                        .add_enabled(has_sel, egui::Button::new("Align With View"))
                        .clicked()
                    {
                        if let Some(id) = state.active_selection_id.clone() {
                            bridge.send_command(
                                NativeGuiCommand::TransformSet {
                                    id,
                                    space: "world".into(),
                                    position: Some(state.scene_cam_pos),
                                    local_position: None,
                                    euler_angles: Some(state.scene_cam_euler),
                                    local_euler_angles: None,
                                    local_scale: None,
                                    undo_group_name: None,
                                },
                                "Align With View",
                                RefreshFlags::new(false, true, false),
                            );
                        }
                        ui.close();
                    }
                    if menu_item_shortcut(ui, "Frame Selected", "F", has_sel) {
                        if let Some(id) = state.active_selection_id.clone() {
                            bridge.send_command(
                                NativeGuiCommand::EditorCameraFocus {
                                    target_id: Some(id),
                                },
                                "Frame Selected",
                                RefreshFlags::NONE,
                            );
                        }
                        ui.close();
                    }
                    append_dynamic_subtree(ui, &dynamic_by_root, "GameObject", bridge);
                });

                // ── Component ─────────────────────────────────────────────────────────────────
                ui.menu_button("Component", |ui| {
                    ui.set_min_width(190.0);
                    let target_id = state.active_selection_id.clone();
                    let enabled = target_id.is_some();

                    ui.menu_button("Physics", |ui| {
                        for comp in [
                            "Rigidbody",
                            "BoxCollider",
                            "SphereCollider",
                            "CapsuleCollider",
                            "MeshCollider",
                        ] {
                            if ui.add_enabled(enabled, egui::Button::new(comp)).clicked() {
                                if let Some(id) = &target_id {
                                    add_component(bridge, id, comp);
                                }
                                ui.close();
                            }
                        }
                    });

                    ui.menu_button("Rendering", |ui| {
                        for comp in ["MeshRenderer", "Light", "Camera"] {
                            if ui.add_enabled(enabled, egui::Button::new(comp)).clicked() {
                                if let Some(id) = &target_id {
                                    add_component(bridge, id, comp);
                                }
                                ui.close();
                            }
                        }
                    });

                    ui.menu_button("Audio", |ui| {
                        if ui
                            .add_enabled(enabled, egui::Button::new("AudioSource"))
                            .clicked()
                        {
                            if let Some(id) = &target_id {
                                add_component(bridge, id, "AudioSource");
                            }
                            ui.close();
                        }
                    });

                    ui.menu_button("Effects", |ui| {
                        if ui
                            .add_enabled(enabled, egui::Button::new("ParticleSystem"))
                            .clicked()
                        {
                            if let Some(id) = &target_id {
                                add_component(bridge, id, "ParticleSystem");
                            }
                            ui.close();
                        }
                    });

                    append_dynamic_subtree(ui, &dynamic_by_root, "Component", bridge);
                });

                // ── Window ────────────────────────────────────────────────────────────────────
                ui.menu_button("Window", |ui| {
                    ui.set_min_width(200.0);
                    ui.menu_button("General", |ui| {
                        for tab in [
                            EditorTab::Hierarchy,
                            EditorTab::Scene,
                            EditorTab::Game,
                            EditorTab::Inspector,
                            EditorTab::Project,
                            EditorTab::Console,
                            EditorTab::Progress,
                            EditorTab::Search,
                        ] {
                            if ui.button(tab.title()).clicked() {
                                layout.focus_or_open(tab);
                                ui.close();
                            }
                        }
                    });
                    ui.menu_button("Search", |ui| {
                        for (text, scope) in [
                            ("New Window", "All"),
                            ("Asset Database", "Assets"),
                            ("Scene", "Hierarchy"),
                            ("Find Files", "Files"),
                        ] {
                            if ui.button(text).clicked() {
                                state.quick_search_filter = scope.into();
                                state.quick_search_query.clear();
                                state.quick_search_selected_idx = 0;
                                layout.focus_or_open(EditorTab::Search);
                                ui.close();
                            }
                        }
                    });
                    ui.menu_button("Rendering", |ui| {
                        for tab in [
                            EditorTab::Lighting,
                            EditorTab::LightExplorer,
                            EditorTab::FrameDebugger,
                        ] {
                            if ui.button(tab.title()).clicked() {
                                layout.focus_or_open(tab);
                                ui.close();
                            }
                        }
                    });
                    ui.menu_button("Animation", |ui| {
                        for tab in [
                            EditorTab::Animation,
                            EditorTab::Animator,
                            EditorTab::AnimatorParameter,
                        ] {
                            if ui.button(tab.title()).clicked() {
                                layout.focus_or_open(tab);
                                ui.close();
                            }
                        }
                    });
                    ui.menu_button("Audio", |ui| {
                        if ui.button("Audio Mixer").clicked() {
                            layout.focus_or_open(EditorTab::AudioMixer);
                            ui.close();
                        }
                    });
                    ui.menu_button("AI", |ui| {
                        if ui.button("Navigation").clicked() {
                            layout.focus_or_open(EditorTab::Navigation);
                            ui.close();
                        }
                    });
                    ui.menu_button("Analysis", |ui| {
                        for tab in [EditorTab::Profiler, EditorTab::SceneValidator] {
                            if ui.button(tab.title()).clicked() {
                                layout.focus_or_open(tab);
                                ui.close();
                            }
                        }
                    });
                    ui.separator();
                    for tab in [
                        EditorTab::PackageManager,
                        EditorTab::BuildSettings,
                        EditorTab::ProjectSettings,
                    ] {
                        if ui.button(tab.title()).clicked() {
                            layout.focus_or_open(tab);
                            ui.close();
                        }
                    }
                    ui.separator();
                    ui.menu_button("Layouts", |ui| {
                        for preset in LayoutPreset::ALL {
                            let active = layout.active_preset == preset;
                            let label = if active {
                                format!("[x] {}", preset.display_name())
                            } else {
                                format!("   {}", preset.display_name())
                            };
                            if ui.button(label).clicked() {
                                state.pending_layout_preset = Some(preset);
                                ui.close();
                            }
                        }
                        ui.separator();
                        if ui.button("Save Layout").clicked() {
                            state.pending_save_layout = true;
                            ui.close();
                        }
                        if ui.button("Reset Layout").clicked() {
                            state.pending_reset_layout = true;
                            ui.close();
                        }
                    });
                    ui.separator();
                    for (name, prev) in [("Next Window", false), ("Previous Window", true)] {
                        if ui.button(name).clicked() {
                            layout.cycle_window(prev);
                            ui.close();
                        }
                    }
                    append_dynamic_subtree(ui, &dynamic_by_root, "Window", bridge);
                });

                // ── Dynamic Top-Level [MenuItem] Roots (Tools & custom roots) ─────────────────
                let mut custom_roots: Vec<String> = dynamic_by_root
                    .keys()
                    .filter(|r| !BUILTIN_MENU_ROOTS.iter().any(|b| b.eq_ignore_ascii_case(r)))
                    .cloned()
                    .collect();
                custom_roots.sort_by(|a, b| {
                    let a_tools = a.eq_ignore_ascii_case("Tools");
                    let b_tools = b.eq_ignore_ascii_case("Tools");
                    b_tools.cmp(&a_tools).then_with(|| a.cmp(b))
                });
                for root in custom_roots {
                    if let Some(items) = dynamic_by_root.get(&root) {
                        ui.menu_button(&root, |ui| {
                            ui.set_min_width(190.0);
                            let tree = build_menu_tree(items, &root);
                            render_menu_tree(ui, &tree, bridge);
                        });
                    }
                }

                // ── Help ──────────────────────────────────────────────────────────────────────
                ui.menu_button("Help", |ui| {
                    ui.set_min_width(180.0);
                    if ui.button("Keyboard Shortcuts...").clicked() {
                        show_shortcuts = true;
                        ui.close();
                    }
                    if ui.button("About Unbound").clicked() {
                        show_about = true;
                        ui.close();
                    }
                    append_dynamic_subtree(ui, &dynamic_by_root, "Help", bridge);
                });

                // ── Right side: ONLY the clean active scene name ──────────────────────────────
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    let scene_label = state.active_scene_label();
                    let dirty = scene_label.ends_with('*');
                    ui.label(
                        RichText::new(scene_label)
                            .size(crate::theme::LABEL_FONT)
                            .color(if dirty { theme.text } else { theme.text_2 }),
                    );
                });
            });
        });

    // Optional Help modals
    if show_shortcuts {
        egui::Window::new("Keyboard Shortcuts")
            .collapsible(false)
            .resizable(false)
            .anchor(egui::Align2::CENTER_CENTER, vec2(0.0, 0.0))
            .open(&mut show_shortcuts)
            .show(&ctx, |ui| {
                ui.set_min_width(340.0);
                let rows = [
                    ("View / Move / Rotate / Scale", "Q / W / E / R"),
                    ("Rect / Transform Tool", "T / Y"),
                    ("Toggle Pivot / Center", "Z"),
                    ("Toggle Local / Global", "X"),
                    ("Frame Selected", "F"),
                    ("Lock Camera to Selected", "Shift+F"),
                    ("Play / Stop", &format!("{cmd}+P")),
                    ("Pause / Resume", &format!("{cmd}+Shift+P")),
                    ("Step Frame", &format!("{cmd}+Alt+P")),
                    ("Quick Search", &format!("{cmd}+K")),
                    ("Save All Scenes", &format!("{cmd}+S")),
                    ("Undo / Redo", &format!("{cmd}+Z / {cmd}+Shift+Z")),
                    ("Create Empty GameObject", &format!("{cmd}+Shift+N")),
                    ("Duplicate Selected", &format!("{cmd}+D")),
                    ("Maximize Hovered Panel", "Shift+Space"),
                ];
                egui::Grid::new("help_shortcuts_grid")
                    .num_columns(2)
                    .striped(true)
                    .spacing([24.0, 5.0])
                    .show(ui, |ui| {
                        for (action, keys) in rows {
                            ui.label(RichText::new(action).size(11.5).color(theme.text));
                            ui.label(
                                RichText::new(keys)
                                    .size(11.0)
                                    .monospace()
                                    .color(theme.text_2),
                            );
                            ui.end_row();
                        }
                    });
            });
    }

    if show_about {
        egui::Window::new("About Unbound")
            .collapsible(false)
            .resizable(false)
            .anchor(egui::Align2::CENTER_CENTER, vec2(0.0, 0.0))
            .open(&mut show_about)
            .show(&ctx, |ui| {
                ui.set_min_width(300.0);
                ui.horizontal(|ui| {
                    widgets::icon_widget(ui, 24.0, IconKind::Cube, theme.sem_prefab);
                    ui.vertical(|ui| {
                        ui.label(
                            RichText::new("Unbound Editor")
                                .size(15.0)
                                .strong()
                                .color(theme.text),
                        );
                        let ver = if state.status.unity_version.is_empty() {
                            unbound_compat::DEFAULT_FAMILY.to_string()
                        } else {
                            state.status.unity_version.clone()
                        };
                        ui.label(
                            RichText::new(format!("Target API Compatibility: {ver}"))
                                .size(11.5)
                                .color(theme.text_2),
                        );
                    });
                });
                ui.add_space(6.0);
                ui.label(
                    RichText::new(
                        "Native Rust + wgpu + CoreCLR Editor hosting Unity project sources directly.",
                    )
                    .size(11.0)
                    .color(theme.text_3),
                );
            });
    }

    ctx.data_mut(|d| {
        d.insert_temp(shortcuts_id, show_shortcuts);
        d.insert_temp(about_id, show_about);
    });
}

/// Renders the main Editor Toolbar:
/// - Left: Segmented Transform tools (`Q`/`W`/`E`/`R`/`T`/`Y`), `Pivot`/`Center` (`Z`), `Local`/`Global` (`X`)
/// - Center: Play / Pause / Step segmented control with active Play accent tint
/// - Right: Quick Search trigger, Layout preset dropdown, and Theme quick-switcher
pub fn show_toolbar(
    ui: &mut Ui,
    state: &mut EditorState,
    layout: &mut EditorDockLayout,
    bridge: &EditorBridge,
) {
    let theme = state.theme.clone();
    let bar_fill = if state.status.is_playing {
        tint_play(theme.panel, theme.sem_play, 0.14)
    } else {
        theme.panel
    };

    egui::Panel::top("editor_toolbar")
        .show_separator_line(false)
        .exact_size(38.0)
        .frame(
            egui::Frame::NONE
                .fill(bar_fill)
                .inner_margin(Margin::symmetric(10, 0)),
        )
        .show(ui, |ui| {
            let full_rect = ui.max_rect();

            // ── Left Zone: Transform Tools + Pivot / Space ────────────────────────────────────
            ui.horizontal_centered(|ui| {
                ui.spacing_mut().item_spacing.x = 5.;

                // Segmented Tool Group
                toolbar_group(ui, |ui| {
                    let tools = [
                        (EditorTool::View, IconKind::ViewTool, "View Tool (Q)"),
                        (EditorTool::Move, IconKind::MoveTool, "Move Tool (W)"),
                        (EditorTool::Rotate, IconKind::RotateTool, "Rotate Tool (E)"),
                        (EditorTool::Scale, IconKind::ScaleTool, "Scale Tool (R)"),
                        (EditorTool::Rect, IconKind::RectTool, "Rect Tool (T)"),
                        (
                            EditorTool::Transform,
                            IconKind::TransformTool,
                            "Transform Tool (Y)",
                        ),
                    ];
                    for (tool, icon, tip) in tools {
                        let active = state.active_tool == tool;
                        if widgets::toolbar_icon_btn(ui, &theme, active, false, icon, tip).clicked()
                        {
                            state.active_tool = tool;
                            bridge.send_command(
                                NativeGuiCommand::EditorToolSet {
                                    tool: Some(tool.as_mcp_str().into()),
                                    pivot_space: None,
                                },
                                format!("Set {}", tool.display_name()),
                                RefreshFlags::NONE,
                            );
                        }
                    }
                });

                ui.separator();
                // Segmented Pivot Mode & Coordinate Space
                toolbar_group(ui, |ui| {
                    if widgets::toolbar_label(
                        ui,
                        &theme,
                        false,
                        (full_rect.width() > 900.).then_some(IconKind::Pivot),
                        state.pivot_mode.display_name(),
                        "Toggle Pivot / Center handle position (Z)",
                    )
                    .clicked()
                    {
                        state.pivot_mode = state.pivot_mode.toggle();
                        bridge.send_command(
                            NativeGuiCommand::EditorCameraSet {
                                patch: Box::new(EditorCameraPatch {
                                    pivot_mode: Some(state.pivot_mode.as_mcp_str().into()),
                                    ..Default::default()
                                }),
                            },
                            "Toggle Pivot Mode",
                            RefreshFlags::NONE,
                        );
                    }
                    if widgets::toolbar_label(
                        ui,
                        &theme,
                        false,
                        (full_rect.width() > 900.).then_some(IconKind::Global),
                        state.pivot_space.display_name(),
                        "Toggle Local / Global handle orientation (X)",
                    )
                    .clicked()
                    {
                        state.pivot_space = state.pivot_space.toggle();
                        bridge.send_command(
                            NativeGuiCommand::EditorToolSet {
                                tool: None,
                                pivot_space: Some(state.pivot_space.as_mcp_str().into()),
                            },
                            "Toggle Pivot Space",
                            RefreshFlags::NONE,
                        );
                    }
                });

                // ── Right Zone: Quick Search, Layout dropdown, Theme switcher ─────────────────
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ui.spacing_mut().item_spacing.x = 3.;

                    // Compact Theme quick-switcher (Noir / Slate / Classic / Light)
                    let active_theme_name = state
                        .theme
                        .preset
                        .map(ThemePreset::display_name)
                        .unwrap_or("Custom");
                    widgets::toolbar_menu(ui, &theme, None, active_theme_name, true, |ui| {
                        for preset in ThemePreset::ALL {
                            let selected = state.theme.preset == Some(preset);
                            if ui
                                .selectable_label(selected, preset.display_name())
                                .clicked()
                            {
                                state.set_theme_preset(preset);
                            }
                        }
                    });

                    // Layout preset dropdown
                    widgets::toolbar_menu(
                        ui,
                        &theme,
                        (full_rect.width() > 900.).then_some(IconKind::Layout),
                        layout.active_preset.display_name(),
                        true,
                        |ui| {
                            ui.set_min_width(140.0);
                            for preset in LayoutPreset::ALL {
                                let active = layout.active_preset == preset;
                                let label = preset.display_name();
                                if ui.selectable_label(active, label).clicked() {
                                    state.pending_layout_preset = Some(preset);
                                    ui.close();
                                }
                            }
                            ui.separator();
                            if ui.button("Save Layout").clicked() {
                                state.pending_save_layout = true;
                                ui.close();
                            }
                            if ui.button("Reset Layout").clicked() {
                                state.pending_reset_layout = true;
                                ui.close();
                            }
                        },
                    );

                    // Quick Search trigger button
                    let cmd = shortcuts::cmd_label();
                    let search_btn = widgets::toolbar_label(
                        ui,
                        &theme,
                        false,
                        Some(IconKind::Search),
                        &format!("Search   {cmd} K"),
                        "Open Quick Search",
                    );
                    if search_btn.clicked() {
                        state.quick_search_open = true;
                        state.quick_search_selected_idx = 0;
                    }
                });
            });

            // ── Center Zone: Play / Pause / Step segmented control ────────────────────────────
            let center_w = 132.0;
            let center_rect =
                egui::Rect::from_center_size(full_rect.center(), vec2(center_w, 28.0));
            let mut center_ui = ui.new_child(
                egui::UiBuilder::new()
                    .max_rect(center_rect)
                    .layout(egui::Layout::left_to_right(egui::Align::Center)),
            );
            toolbar_group(&mut center_ui, |ui| {
                let cmd = shortcuts::cmd_label();
                if widgets::toolbar_icon_btn(
                    ui,
                    &theme,
                    state.status.is_playing,
                    true,
                    if state.status.is_playing {
                        IconKind::Stop
                    } else {
                        IconKind::Play
                    },
                    &format!("Play / Stop ({cmd}+P)"),
                )
                .clicked()
                {
                    toggle_play(state, bridge);
                }

                if widgets::toolbar_icon_btn(
                    ui,
                    &theme,
                    state.status.is_paused,
                    true,
                    IconKind::Pause,
                    &format!("Pause / Resume ({cmd}+Shift+P)"),
                )
                .clicked()
                {
                    toggle_pause(state, bridge);
                }

                ui.add_enabled_ui(state.status.is_playing, |ui| {
                    if widgets::toolbar_icon_btn(
                        ui,
                        &theme,
                        false,
                        false,
                        IconKind::Step,
                        &format!("Step Frame ({cmd}+Alt+P)"),
                    )
                    .clicked()
                    {
                        bridge.send_command(
                            NativeGuiCommand::PlayStep { frames: 1 },
                            "Step Frame",
                            RefreshFlags::new(true, true, false),
                        );
                    }
                });
            });
        });
}

/// Renders the bottom Status Bar:
/// - Left: Latest Console log line (clickable to focus Console) or brief status toast
/// - Right: console counts or the current background operation.
pub fn show_status_bar(ui: &mut Ui, state: &mut EditorState, layout: &mut EditorDockLayout) {
    let theme = state.theme.clone();

    // Expire old status toasts cleanly
    if let Some((_, ts)) = &state.status_toast
        && ts.elapsed() > Duration::from_secs(4)
    {
        state.status_toast = None;
    }

    egui::Panel::bottom("editor_statusbar")
        .show_separator_line(false)
        .exact_size(crate::theme::FIELD_HEIGHT)
        .frame(
            egui::Frame::NONE
                .fill(theme.panel)
                .inner_margin(Margin::symmetric(10, 0)),
        )
        .show(ui, |ui| {
            ui.horizontal_centered(|ui| {
                ui.spacing_mut().item_spacing.x = 6.0;

                let message_w = (ui.available_width() - 184.).max(40.);
                ui.allocate_ui_with_layout(
                    vec2(message_w, 20.),
                    egui::Layout::left_to_right(egui::Align::Center),
                    |ui| {
                        ui.set_width(message_w);
                        // Left: brief toast OR latest Console log line (clickable to focus Console)
                        if let Some((toast_msg, _)) = &state.status_toast {
                            widgets::icon_widget(ui, 12.0, IconKind::Info, theme.sem_prefab);
                            ui.add(
                                egui::Label::new(
                                    RichText::new(toast_msg).size(12.).color(theme.text_2),
                                )
                                .truncate(),
                            );
                        } else if let Some(entry) = state.console_entries.last() {
                            let (icon, color) = match entry.level {
                                ConsoleLevel::Log => (IconKind::Info, theme.text_3),
                                ConsoleLevel::Warning => (IconKind::Warning, theme.sem_warn),
                                ConsoleLevel::Error
                                | ConsoleLevel::Assert
                                | ConsoleLevel::Exception => (IconKind::Error, theme.sem_err),
                            };
                            let single_line =
                                entry.message.lines().next().unwrap_or(&entry.message);
                            let entry_seq = entry.seq;
                            let resp = ui
                                .horizontal(|ui| {
                                    ui.spacing_mut().item_spacing.x = 5.0;
                                    widgets::icon_widget(ui, 12.0, icon, color);
                                    ui.add(
                                        egui::Label::new(
                                            RichText::new(single_line)
                                                .size(12.)
                                                .color(theme.text_2),
                                        )
                                        .truncate()
                                        .sense(Sense::click()),
                                    )
                                })
                                .inner;
                            if resp.clicked() {
                                state.console_selected_seq = Some(entry_seq);
                                layout.focus_or_open(EditorTab::Console);
                            }
                            resp.on_hover_text("Click to open Console");
                        } else {
                            widgets::icon_widget(ui, 14., IconKind::Check, theme.sem_ok);
                            ui.add(
                                egui::Label::new(
                                    RichText::new(state.active_scene_label())
                                        .size(12.)
                                        .color(theme.text_2),
                                )
                                .truncate(),
                            );
                        }
                    },
                );
                if state.status.phase.is_busy() {
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        ui.spacing_mut().item_spacing.x = 6.0;
                        let busy_text = match state.status.phase {
                            SessionPhase::Compiling => "Compiling...",
                            SessionPhase::ReloadingDomain => "Reloading...",
                            SessionPhase::EnteringPlay => "Entering Play...",
                            SessionPhase::ExitingPlay => "Exiting Play...",
                            SessionPhase::Starting => "Starting...",
                            _ => "Working...",
                        };
                        ui.label(RichText::new(busy_text).size(12.).color(theme.text_2));
                        ui.add(egui::Spinner::new().size(12.0));
                    });
                } else {
                    let counts = &state.console_counts;
                    let pending_shaders = unbound_app::render::async_shader_config::pending_count();
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        ui.spacing_mut().item_spacing.x = 7.;
                        for (icon, count, color) in [
                            (
                                IconKind::Error,
                                counts.errors + counts.exceptions,
                                theme.sem_err,
                            ),
                            (IconKind::Warning, counts.warnings, theme.sem_warn),
                            (IconKind::Info, counts.logs, theme.text_2),
                        ] {
                            let resp = ui
                                .allocate_ui_with_layout(
                                    vec2(42., 20.),
                                    egui::Layout::right_to_left(egui::Align::Center),
                                    |ui| {
                                        ui.set_min_width(40.);
                                        ui.label(
                                            RichText::new(if count > 999 {
                                                "999+".into()
                                            } else {
                                                count.to_string()
                                            })
                                            .size(12.)
                                            .color(theme.text_2),
                                        );
                                        widgets::icon_widget(ui, 17., icon, color);
                                    },
                                )
                                .response
                                .interact(Sense::click());
                            if resp.clicked() {
                                layout.focus_or_open(EditorTab::Console);
                            }
                        }
                        if pending_shaders > 0 {
                            ui.add_space(6.0);
                            ui.label(
                                RichText::new(format!("Shaders ({pending_shaders})"))
                                    .size(11.5)
                                    .color(Color32::from_rgb(0, 215, 225)),
                            );
                            ui.add(egui::Spinner::new().size(11.0));
                        }
                    });
                }
            });
        });
}

// ── Helpers ──────────────────────────────────────────────────────────────────────────────────────

fn toolbar_group(ui: &mut Ui, content: impl FnOnce(&mut Ui)) {
    egui::Frame::NONE
        .corner_radius(CornerRadius::same(4))
        .show(ui, |ui| {
            ui.horizontal_centered(|ui| {
                ui.spacing_mut().item_spacing.x = 3.;
                content(ui);
            });
        });
}

fn menu_item_shortcut(ui: &mut Ui, label: &str, shortcut: &str, enabled: bool) -> bool {
    ui.add_enabled(enabled, egui::Button::new(label).shortcut_text(shortcut))
        .clicked()
}

fn toggle_play(state: &mut EditorState, bridge: &EditorBridge) {
    if state.status.is_playing {
        bridge.send_command(
            NativeGuiCommand::PlayStop,
            "Stop Play",
            RefreshFlags::new(true, true, false),
        );
    } else {
        crate::app::request_prefab_stage_exit(
            state,
            bridge,
            crate::state::PrefabStageExitAction::PlayEnter,
        );
    }
}

fn toggle_pause(state: &mut EditorState, bridge: &EditorBridge) {
    if !state.status.is_playing {
        return;
    }
    let cmd = if state.status.is_paused {
        NativeGuiCommand::PlayResume
    } else {
        NativeGuiCommand::PlayPause
    };
    bridge.send_command(cmd, "Toggle Pause", RefreshFlags::NONE);
}

fn add_component(bridge: &EditorBridge, go_id: &str, comp_type: &str) {
    bridge.send_command(
        NativeGuiCommand::ComponentAdd {
            game_object_id: go_id.into(),
            type_name: comp_type.into(),
        },
        format!("Add {comp_type}"),
        RefreshFlags::new(true, true, false),
    );
}

fn create_object_with_components(
    bridge: &EditorBridge,
    name: &str,
    components: &[&str],
    parent_id: Option<&str>,
) {
    bridge.send_command(
        NativeGuiCommand::GameObjectCreate {
            name: name.into(),
            primitive: None,
            parent_id: parent_id.map(str::to_string),
            scene: None,
            position: None,
            local_euler: None,
            components: components.iter().map(|c| (*c).to_string()).collect(),
            light_type: None,
            select: false,
            undo_group_name: Some(format!("Create {name}")),
        },
        format!("Create {name}"),
        RefreshFlags::new(true, true, false),
    );
}

fn create_light_object(
    bridge: &EditorBridge,
    name: &str,
    light_type: i32,
    parent_id: Option<&str>,
) {
    bridge.send_command(
        NativeGuiCommand::GameObjectCreate {
            name: name.into(),
            primitive: None,
            parent_id: parent_id.map(str::to_string),
            scene: None,
            position: None,
            local_euler: None,
            components: vec!["Light".into()],
            light_type: Some(light_type),
            select: false,
            undo_group_name: Some(format!("Create {name}")),
        },
        format!("Create {name}"),
        RefreshFlags::new(true, true, false),
    );
}

fn unique_asset_path(assets: &[AssetEntry], folder: &str, base: &str, ext: &str) -> String {
    let clean_folder = folder.trim_end_matches('/');
    let prefix = if clean_folder.is_empty() {
        "Assets"
    } else {
        clean_folder
    };
    let candidate = format!("{prefix}/{base}{ext}");
    if !assets
        .iter()
        .any(|a| a.path.eq_ignore_ascii_case(&candidate))
    {
        return candidate;
    }
    for n in 1..1000 {
        let next = format!("{prefix}/{base} {n}{ext}");
        if !assets.iter().any(|a| a.path.eq_ignore_ascii_case(&next)) {
            return next;
        }
    }
    candidate
}

fn tint_play(base: Color32, accent: Color32, factor: f32) -> Color32 {
    let inv = 1.0 - factor;
    Color32::from_rgb(
        (f32::from(base.r()) * inv + f32::from(accent.r()) * factor).round() as u8,
        (f32::from(base.g()) * inv + f32::from(accent.g()) * factor).round() as u8,
        (f32::from(base.b()) * inv + f32::from(accent.b()) * factor).round() as u8,
    )
}

const MINIMAL_SCENE_YAML: &str = "%YAML 1.1\n\
%TAG !u! tag:unity3d.com,2011:\n\
--- !u!29 &1\n\
OcclusionCullingSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 2\n\
--- !u!104 &2\n\
RenderSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 10\n\
  m_Fog: 0\n\
  m_AmbientSkyColor: {r: 0.212, g: 0.227, b: 0.259, a: 1}\n\
  m_AmbientIntensity: 1\n\
--- !u!157 &3\n\
LightmapSettings:\n\
  m_ObjectHideFlags: 0\n\
  serializedVersion: 13\n\
--- !u!196 &4\n\
NavMeshSettings:\n\
  serializedVersion: 2\n\
  m_ObjectHideFlags: 0\n";

// ── Dynamic [MenuItem] Tree ──────────────────────────────────────────────────────────────────────

#[derive(Default)]
struct MenuNode {
    submenus: BTreeMap<String, MenuNode>,
    leaves: Vec<(String, DynamicMenuItem)>,
    min_priority: i32,
}

fn append_dynamic_subtree(
    ui: &mut Ui,
    by_root: &BTreeMap<String, Vec<DynamicMenuItem>>,
    root: &str,
    bridge: &EditorBridge,
) {
    let Some((_, items)) = by_root.iter().find(|(k, _)| k.eq_ignore_ascii_case(root)) else {
        return;
    };
    if items.is_empty() {
        return;
    }
    let tree = build_menu_tree(items, root);
    if tree.submenus.is_empty() && tree.leaves.is_empty() {
        return;
    }
    ui.separator();
    render_menu_tree(ui, &tree, bridge);
}

fn build_menu_tree(items: &[DynamicMenuItem], root: &str) -> MenuNode {
    let mut tree = MenuNode {
        submenus: BTreeMap::new(),
        leaves: Vec::new(),
        min_priority: i32::MAX,
    };
    for item in items {
        let trimmed = item.path.trim_start_matches('/');
        let Some((first, rest)) = trimmed.split_once('/') else {
            continue;
        };
        if !first.eq_ignore_ascii_case(root) || rest.is_empty() {
            continue;
        }
        let segments: Vec<&str> = rest.split('/').filter(|s| !s.is_empty()).collect();
        if segments.is_empty() {
            continue;
        }
        insert_menu_segments(&mut tree, &segments, item);
    }
    tree
}

fn insert_menu_segments(node: &mut MenuNode, segments: &[&str], item: &DynamicMenuItem) {
    node.min_priority = node.min_priority.min(item.priority);
    if segments.len() == 1 {
        node.leaves.push((segments[0].to_string(), item.clone()));
    } else {
        let child = node
            .submenus
            .entry(segments[0].to_string())
            .or_insert_with(|| MenuNode {
                submenus: BTreeMap::new(),
                leaves: Vec::new(),
                min_priority: item.priority,
            });
        insert_menu_segments(child, &segments[1..], item);
    }
}

enum MenuEntry<'a> {
    Submenu(&'a str, &'a MenuNode, i32),
    Leaf(&'a str, &'a DynamicMenuItem, i32),
}

fn render_menu_tree(ui: &mut Ui, node: &MenuNode, bridge: &EditorBridge) {
    let mut entries: Vec<MenuEntry<'_>> =
        Vec::with_capacity(node.submenus.len() + node.leaves.len());
    for (name, sub) in &node.submenus {
        entries.push(MenuEntry::Submenu(name.as_str(), sub, sub.min_priority));
    }
    for (name, leaf) in &node.leaves {
        entries.push(MenuEntry::Leaf(name.as_str(), leaf, leaf.priority));
    }
    entries.sort_by(|a, b| {
        let pa = match a {
            MenuEntry::Submenu(_, _, p) | MenuEntry::Leaf(_, _, p) => *p,
        };
        let pb = match b {
            MenuEntry::Submenu(_, _, p) | MenuEntry::Leaf(_, _, p) => *p,
        };
        let na = match a {
            MenuEntry::Submenu(n, _, _) | MenuEntry::Leaf(n, _, _) => *n,
        };
        let nb = match b {
            MenuEntry::Submenu(n, _, _) | MenuEntry::Leaf(n, _, _) => *n,
        };
        pa.cmp(&pb).then_with(|| na.cmp(nb))
    });

    let mut prev_priority: Option<i32> = None;
    for entry in entries {
        let prio = match entry {
            MenuEntry::Submenu(_, _, p) | MenuEntry::Leaf(_, _, p) => p,
        };
        if let Some(prev) = prev_priority
            && prio.saturating_sub(prev) > 10
        {
            ui.separator();
        }
        prev_priority = Some(prio);

        match entry {
            MenuEntry::Submenu(name, sub, _) => {
                ui.menu_button(name, |ui| {
                    render_menu_tree(ui, sub, bridge);
                });
            }
            MenuEntry::Leaf(name, item, _) => {
                let label = if item.checked {
                    format!("[x] {name}")
                } else {
                    name.to_string()
                };
                if ui
                    .add_enabled(item.enabled, egui::Button::new(label))
                    .clicked()
                {
                    bridge.send_command(
                        NativeGuiCommand::MenuExecute {
                            path: item.path.clone(),
                        },
                        item.path.clone(),
                        RefreshFlags::new(true, true, true),
                    );
                    ui.close();
                }
            }
        }
    }
}
