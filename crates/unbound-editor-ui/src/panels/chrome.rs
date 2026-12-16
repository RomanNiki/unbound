//! Editor window chrome: top Menu Bar (with dynamic `[MenuItem]` mounting),
//! primary Toolbar (Tools, Play/Pause/Step, Quick Search, Layout, Theme),
//! and clean Unity-style bottom Status Bar.

use crate::{
    bridge::{EditorBridge, EditorCameraPatch, NativeGuiCommand, RefreshFlags},
    layout::{EditorDockLayout, EditorTab, LayoutPreset},
    shortcuts::{CompiledShortcutMap, ShortcutAction},
    state::{AssetEntry, DynamicMenuItem, EditorState, EditorTool},
    theme::ThemePreset,
    widgets::{self, IconKind},
};
use egui::{Color32, CornerRadius, Id, Margin, RichText, Sense, Stroke, Ui, vec2};
use std::{collections::BTreeMap, sync::Arc, time::Duration};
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
    let play_tint = state.preferences.colors.playmode_color();
    let bar_fill = if state.status.is_playing && state.preferences.general.apply_playmode_tint {
        tint_play(theme.chrome, play_tint, 0.16)
    } else {
        theme.chrome
    };

    let ctx = ui.ctx().clone();
    let about_id = Id::NULL.with("unbound_help_about_modal");
    let mut show_about = ctx.data_mut(|d| d.get_temp::<bool>(about_id).unwrap_or(false));

    let dynamic_by_root = state.dynamic_menus_by_root.clone();
    let compiled_shortcuts = Arc::clone(&state.shortcuts_compiled);
    let hint = |action: ShortcutAction| compiled_shortcuts.display_hint(action);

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
                if cfg!(target_os = "macos") {
                    ui.menu_button(crate::theme::heading("Unbound"), |ui| {
                        ui.set_min_width(210.0);
                        if ui.button("About Unbound").clicked() {
                            show_about = true;
                            ui.close();
                        }
                        ui.separator();
                        if menu_item_shortcut(
                            ui,
                            "Settings...",
                            hint(ShortcutAction::OpenPreferences),
                            true,
                        ) {
                            layout.focus_or_open(EditorTab::Preferences);
                            ui.close();
                        }
                        if menu_item_shortcut(
                            ui,
                            "Shortcuts...",
                            hint(ShortcutAction::OpenShortcutsManager),
                            true,
                        ) {
                            layout.focus_or_open(EditorTab::ShortcutsManager);
                            ui.close();
                        }
                        ui.separator();
                        if ui.button("Quit Unbound").clicked() {
                            state.quit_requested = true;
                            ui.close();
                        }
                    });
                } else {
                    ui.label(crate::theme::heading("Unbound"));
                }
                ui.add_space(6.);
                ui.visuals_mut().widgets.inactive.weak_bg_fill = Color32::TRANSPARENT;
                ui.visuals_mut().widgets.inactive.bg_stroke = Stroke::NONE;

                // ── File ──────────────────────────────────────────────────────────────────────
                ui.menu_button("File", |ui| {
                    ui.set_min_width(225.0);
                    if menu_item_shortcut(ui, "New Scene", hint(ShortcutAction::NewScene), true) {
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
                    if menu_item_shortcut(
                        ui,
                        "Open Scene...",
                        hint(ShortcutAction::OpenScene),
                        true,
                    ) {
                        state.open_scene_modal_open = true;
                        state.open_scene_modal_search.clear();
                        ui.close();
                    }
                    if ui.button("Open Project / Hub...").clicked() {
                        state.reopen_launcher_requested = true;
                        state.quit_requested = true;
                        ui.close();
                    }
                    ui.separator();
                    if menu_item_shortcut(ui, "Save", hint(ShortcutAction::SaveScene), true) {
                        crate::app::trigger_save_active_stage(state, bridge);
                        ui.close();
                    }
                    if menu_item_shortcut(ui, "Save As...", hint(ShortcutAction::SaveSceneAs), true)
                    {
                        state.save_scene_as_modal =
                            Some(crate::app::default_save_scene_path(state));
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
                    append_dynamic_subtree(
                        ui,
                        &dynamic_by_root,
                        "File",
                        bridge,
                        &compiled_shortcuts,
                    );
                    ui.separator();
                    if ui.button("Exit").clicked() {
                        state.quit_requested = true;
                        ui.close();
                    }
                });

                // ── Edit ──────────────────────────────────────────────────────────────────────
                ui.menu_button("Edit", |ui| {
                    ui.set_min_width(220.0);
                    if menu_item_shortcut(ui, "Undo", hint(ShortcutAction::Undo), true) {
                        bridge.send_command(
                            NativeGuiCommand::Undo { steps: 1 },
                            "Undo",
                            RefreshFlags::new(true, true, false),
                        );
                        ui.close();
                    }
                    if menu_item_shortcut(ui, "Redo", hint(ShortcutAction::Redo), true) {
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
                    if menu_item_shortcut(ui, "Cut", hint(ShortcutAction::CutSelected), has_sel) {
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
                    if menu_item_shortcut(ui, "Copy", hint(ShortcutAction::CopySelected), has_sel) {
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
                        hint(ShortcutAction::PasteSelected),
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
                    if menu_item_shortcut(
                        ui,
                        "Duplicate",
                        hint(ShortcutAction::DuplicateSelected),
                        has_sel,
                    ) {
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
                    if menu_item_shortcut(
                        ui,
                        "Delete",
                        hint(ShortcutAction::DeleteSelected),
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
                    if menu_item_shortcut(ui, "Select All", hint(ShortcutAction::SelectAll), true) {
                        crate::app::trigger_select_all_hierarchy(state, bridge);
                        ui.close();
                    }
                    if menu_item_shortcut(
                        ui,
                        "Deselect All",
                        hint(ShortcutAction::DeselectAll),
                        has_sel,
                    ) {
                        crate::app::trigger_deselect_all(state, bridge);
                        ui.close();
                    }
                    ui.separator();
                    let play_label = if state.status.is_playing {
                        "Stop Play"
                    } else {
                        "Play"
                    };
                    if menu_item_shortcut(ui, play_label, hint(ShortcutAction::TogglePlay), true) {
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
                        hint(ShortcutAction::TogglePause),
                        state.status.is_playing,
                    ) {
                        toggle_pause(state, bridge);
                        ui.close();
                    }
                    if menu_item_shortcut(
                        ui,
                        "Step",
                        hint(ShortcutAction::StepFrame),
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
                    if menu_item_shortcut(
                        ui,
                        "Quick Search...",
                        hint(ShortcutAction::OpenQuickSearch),
                        true,
                    ) {
                        state.quick_search_open = true;
                        state.quick_search_selected_idx = 0;
                        ui.close();
                    }
                    if ui.button("Project Settings...").clicked() {
                        layout.focus_or_open(EditorTab::ProjectSettings);
                        ui.close();
                    }
                    if menu_item_shortcut(
                        ui,
                        "Preferences...",
                        hint(ShortcutAction::OpenPreferences),
                        true,
                    ) {
                        layout.focus_or_open(EditorTab::Preferences);
                        ui.close();
                    }
                    if menu_item_shortcut(
                        ui,
                        "Shortcuts...",
                        hint(ShortcutAction::OpenShortcutsManager),
                        true,
                    ) {
                        layout.focus_or_open(EditorTab::ShortcutsManager);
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
                    append_dynamic_subtree(
                        ui,
                        &dynamic_by_root,
                        "Edit",
                        bridge,
                        &compiled_shortcuts,
                    );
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
                    if menu_item_shortcut(ui, "Refresh", hint(ShortcutAction::RefreshAssets), true)
                    {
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
                    append_dynamic_subtree(
                        ui,
                        &dynamic_by_root,
                        "Assets",
                        bridge,
                        &compiled_shortcuts,
                    );
                });

                // ── GameObject ────────────────────────────────────────────────────────────────
                ui.menu_button("GameObject", |ui| {
                    ui.set_min_width(220.0);
                    let parent_id = state.active_selection_id.clone();

                    if menu_item_shortcut(
                        ui,
                        "Create Empty",
                        hint(ShortcutAction::CreateEmpty),
                        true,
                    ) {
                        bridge.send_command(
                            NativeGuiCommand::GameObjectCreate {
                                name: "GameObject".into(),
                                primitive: None,
                                parent_id: None,
                                scene: None,
                                position: None,
                                local_euler: None,
                                components: Vec::new(),
                                light_type: None,
                                select: true,
                                undo_group_name: None,
                            },
                            "Create Empty",
                            RefreshFlags::new(true, true, false),
                        );
                        ui.close();
                    }
                    if menu_item_shortcut(
                        ui,
                        "Create Empty Child",
                        hint(ShortcutAction::CreateEmptyChild),
                        true,
                    ) {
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
                                select: true,
                                undo_group_name: Some("Create Empty Child".into()),
                            },
                            "Create Empty Child",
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
                    if menu_item_shortcut(
                        ui,
                        "Align With View",
                        hint(ShortcutAction::AlignWithView),
                        has_sel,
                    ) {
                        crate::app::trigger_align_with_view(state, bridge);
                        ui.close();
                    }
                    if menu_item_shortcut(
                        ui,
                        "Move To View",
                        hint(ShortcutAction::MoveToView),
                        has_sel,
                    ) {
                        crate::app::trigger_move_to_view(state, bridge);
                        ui.close();
                    }
                    if ui
                        .add_enabled(has_sel, egui::Button::new("Align View to Selected"))
                        .clicked()
                    {
                        if let Some(tf) = state.inspected_transform.as_ref() {
                            bridge.send_command(
                                NativeGuiCommand::EditorCameraSet {
                                    patch: Box::new(EditorCameraPatch {
                                        position: Some(tf.world_position),
                                        euler_angles: Some(tf.world_euler_angles),
                                        ..Default::default()
                                    }),
                                },
                                "Align View to Selected",
                                RefreshFlags::NONE,
                            );
                        } else if let Some(id) = state.active_selection_id.clone() {
                            bridge.send_command(
                                NativeGuiCommand::EditorCameraFocus {
                                    target_id: Some(id),
                                },
                                "Align View to Selected",
                                RefreshFlags::NONE,
                            );
                        }
                        ui.close();
                    }
                    if menu_item_shortcut(
                        ui,
                        "Frame Selected",
                        hint(ShortcutAction::FrameSelected),
                        has_sel,
                    ) {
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
                    append_dynamic_subtree(
                        ui,
                        &dynamic_by_root,
                        "GameObject",
                        bridge,
                        &compiled_shortcuts,
                    );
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

                    append_dynamic_subtree(
                        ui,
                        &dynamic_by_root,
                        "Component",
                        bridge,
                        &compiled_shortcuts,
                    );
                });

                // ── Window ────────────────────────────────────────────────────────────────────
                ui.menu_button("Window", |ui| {
                    ui.set_min_width(200.0);
                    ui.menu_button("General", |ui| {
                        ui.set_min_width(195.0);
                        let general_tabs = [
                            (EditorTab::Scene, Some(ShortcutAction::FocusScene)),
                            (EditorTab::Game, Some(ShortcutAction::FocusGame)),
                            (EditorTab::Inspector, Some(ShortcutAction::FocusInspector)),
                            (EditorTab::Hierarchy, Some(ShortcutAction::FocusHierarchy)),
                            (EditorTab::Project, Some(ShortcutAction::FocusProject)),
                            (EditorTab::Console, Some(ShortcutAction::FocusConsole)),
                            (EditorTab::Progress, None),
                            (EditorTab::Search, Some(ShortcutAction::OpenQuickSearch)),
                        ];
                        for (tab, sc_action) in general_tabs {
                            let sc = sc_action.map(hint).filter(|s| !s.is_empty());
                            let clicked = match sc {
                                Some(s) => menu_item_shortcut(ui, &tab.title(), s, true),
                                None => ui.button(tab.title()).clicked(),
                            };
                            if clicked {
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
                            EditorTab::OcclusionCulling,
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
                        for tab in [
                            EditorTab::Profiler,
                            EditorTab::FrameDebugger,
                            EditorTab::PhysicsDebugger,
                            EditorTab::SceneValidator,
                        ] {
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
                        ui.set_min_width(185.0);
                        render_layouts_menu_contents(ui, state, layout);
                    });
                    ui.separator();
                    if menu_item_shortcut(ui, "Next Window", hint(ShortcutAction::NextWindow), true)
                    {
                        layout.cycle_window(false);
                        ui.close();
                    }
                    if menu_item_shortcut(
                        ui,
                        "Previous Window",
                        hint(ShortcutAction::PreviousWindow),
                        true,
                    ) {
                        layout.cycle_window(true);
                        ui.close();
                    }
                    append_dynamic_subtree(
                        ui,
                        &dynamic_by_root,
                        "Window",
                        bridge,
                        &compiled_shortcuts,
                    );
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
                            render_menu_tree(ui, &tree, bridge, &compiled_shortcuts);
                        });
                    }
                }

                // ── Help ──────────────────────────────────────────────────────────────────────
                ui.menu_button("Help", |ui| {
                    ui.set_min_width(180.0);
                    if ui.button("Shortcuts Manager...").clicked() {
                        layout.focus_or_open(EditorTab::ShortcutsManager);
                        ui.close();
                    }
                    if ui.button("About Unbound").clicked() {
                        show_about = true;
                        ui.close();
                    }
                    append_dynamic_subtree(
                        ui,
                        &dynamic_by_root,
                        "Help",
                        bridge,
                        &compiled_shortcuts,
                    );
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
        d.insert_temp(about_id, show_about);
    });
}

/// Renders the main Editor Toolbar:
/// - Left: Segmented Transform tools, `Pivot`/`Center`, `Local`/`Global`
/// - Center: Play / Pause / Step segmented control with live Playmode tint
/// - Right: Quick Search trigger, Layout preset dropdown, and Theme quick-switcher
pub fn show_toolbar(
    ui: &mut Ui,
    state: &mut EditorState,
    layout: &mut EditorDockLayout,
    bridge: &EditorBridge,
) {
    let theme = state.theme.clone();
    let play_tint = state.preferences.colors.playmode_color();
    let bar_fill = if state.status.is_playing && state.preferences.general.apply_playmode_tint {
        tint_play(theme.panel, play_tint, 0.14)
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

                let compiled = Arc::clone(&state.shortcuts_compiled);

                // Segmented Tool Group
                toolbar_group(ui, |ui| {
                    let tools = [
                        (
                            EditorTool::View,
                            IconKind::ViewTool,
                            compiled.display_tooltip(ShortcutAction::SetTool(EditorTool::View)),
                        ),
                        (
                            EditorTool::Move,
                            IconKind::MoveTool,
                            compiled.display_tooltip(ShortcutAction::SetTool(EditorTool::Move)),
                        ),
                        (
                            EditorTool::Rotate,
                            IconKind::RotateTool,
                            compiled.display_tooltip(ShortcutAction::SetTool(EditorTool::Rotate)),
                        ),
                        (
                            EditorTool::Scale,
                            IconKind::ScaleTool,
                            compiled.display_tooltip(ShortcutAction::SetTool(EditorTool::Scale)),
                        ),
                        (
                            EditorTool::Rect,
                            IconKind::RectTool,
                            compiled.display_tooltip(ShortcutAction::SetTool(EditorTool::Rect)),
                        ),
                        (
                            EditorTool::Transform,
                            IconKind::TransformTool,
                            compiled
                                .display_tooltip(ShortcutAction::SetTool(EditorTool::Transform)),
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
                        compiled.display_tooltip(ShortcutAction::TogglePivotMode),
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
                        compiled.display_tooltip(ShortcutAction::TogglePivotSpace),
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

                    // Layout preset & named custom layout dropdown
                    let active_layout_label = layout.active_display_name().to_string();
                    widgets::toolbar_menu(
                        ui,
                        &theme,
                        (full_rect.width() > 900.).then_some(IconKind::Layout),
                        &active_layout_label,
                        true,
                        |ui| {
                            ui.set_min_width(175.0);
                            render_layouts_menu_contents(ui, state, layout);
                        },
                    );

                    // Quick Search trigger button (zero per-frame alloc)
                    let search_btn = widgets::toolbar_label(
                        ui,
                        &theme,
                        false,
                        Some(IconKind::Search),
                        compiled.toolbar_search_label(),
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
                let compiled = Arc::clone(&state.shortcuts_compiled);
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
                    compiled.display_tooltip(ShortcutAction::TogglePlay),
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
                    compiled.display_tooltip(ShortcutAction::TogglePause),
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
                        compiled.display_tooltip(ShortcutAction::StepFrame),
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
/// - Right: Console counts (clicking opens Console) + live Background Task progress bar
///   (asset import/prewarm, script compile, async shaders, player build) with zero per-frame allocs.
pub fn show_status_bar(ui: &mut Ui, state: &mut EditorState, layout: &mut EditorDockLayout) {
    let theme = state.theme.clone();

    // Expire old status toasts cleanly
    if let Some((_, ts)) = &state.status_toast
        && ts.elapsed() > Duration::from_secs(4)
    {
        state.status_toast = None;
    }

    let bg_active = state.status_bg_progress.active;
    let counters = [
        state.console_counts.errors + state.console_counts.exceptions,
        state.console_counts.warnings,
        state.console_counts.logs,
    ];
    let widths = counters.map(|count| {
        let mut buf = [0; 8];
        25. + format_status_count(count, &mut buf).len() as f32 * 7.5
    });
    let right_reserve = widths.iter().sum::<f32>()
        + 24.
        + if bg_active {
            206.
        } else if state.status.phase.is_busy() {
            128.
        } else {
            0.
        };

    egui::Panel::bottom("editor_statusbar")
        .show_separator_line(false)
        .exact_size(26.)
        .frame(
            egui::Frame::NONE
                .fill(theme.panel)
                .inner_margin(Margin::symmetric(10, 0)),
        )
        .show(ui, |ui| {
            ui.horizontal_centered(|ui| {
                ui.spacing_mut().item_spacing.x = 6.0;

                let message_w = (ui.available_width() - right_reserve).max(40.);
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
                            resp.on_hover_text(&entry.message);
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

                // Right zone: Console severity counts + live background task progress bar.
                let err_count = state.console_counts.errors + state.console_counts.exceptions;
                let warn_count = state.console_counts.warnings;
                let log_count = state.console_counts.logs;
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ui.spacing_mut().item_spacing.x = 7.;
                    for ((icon, count, color), width) in [
                        (IconKind::Error, err_count, theme.sem_err),
                        (IconKind::Warning, warn_count, theme.sem_warn),
                        (IconKind::Info, log_count, theme.text_2),
                    ]
                    .into_iter()
                    .zip(widths)
                    {
                        let mut cnt_buf = [0u8; 8];
                        let cnt_text = format_status_count(count, &mut cnt_buf);
                        let resp = ui
                            .allocate_ui_with_layout(
                                vec2(width, 20.),
                                egui::Layout::right_to_left(egui::Align::Center),
                                |ui| {
                                    ui.set_width(width);
                                    ui.label(
                                        RichText::new(cnt_text)
                                            .monospace()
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

                    if state.status_bg_progress.active {
                        ui.add_space(4.0);
                        let bar_resp = paint_status_progress_pill(
                            ui,
                            &theme,
                            state.status_bg_progress.task_label.as_str(),
                            state.status_bg_progress.determinate,
                            state.status_bg_progress.fraction,
                        );
                        if bar_resp.clicked() {
                            state.status_progress_popup_open = !state.status_progress_popup_open;
                        }
                        if !state.status_bg_progress.detail_label.is_empty() {
                            bar_resp.on_hover_text(state.status_bg_progress.detail_label.as_str());
                        } else {
                            bar_resp.on_hover_text("Click to inspect Background Tasks");
                        }
                    } else if state.status.phase.is_busy() {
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
                    }
                });
            });
        });
}

fn format_status_count(count: usize, buf: &mut [u8; 8]) -> &str {
    use std::io::Write as _;
    let mut cur = std::io::Cursor::new(&mut buf[..]);
    if count > 999 {
        let _ = cur.write_all(b"999+");
    } else {
        let _ = write!(cur, "{count}");
    }
    let len = cur.position() as usize;
    std::str::from_utf8(&buf[..len]).unwrap_or("0")
}

fn paint_status_progress_pill(
    ui: &mut Ui,
    theme: &crate::theme::Theme,
    label: &str,
    determinate: bool,
    fraction: f32,
) -> egui::Response {
    let resp = ui
        .horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 6.0;
            // Compact Unity-style progress bar
            let (bar_rect, bar_resp) = ui.allocate_exact_size(vec2(68.0, 8.0), Sense::click());
            let painter = ui.painter();
            painter.rect_filled(bar_rect, CornerRadius::same(4), theme.border);
            if determinate {
                let fill_w = (bar_rect.width() * fraction.clamp(0.0, 1.0)).max(2.0);
                let fill_rect =
                    egui::Rect::from_min_size(bar_rect.min, vec2(fill_w, bar_rect.height()));
                painter.rect_filled(fill_rect, CornerRadius::same(4), theme.sem_prefab);
            } else {
                let t = ui.input(|i| i.time) as f32;
                let phase = (t * 0.85) % 1.0;
                let seg_w = bar_rect.width() * 0.36;
                let travel = bar_rect.width() - seg_w;
                let x = bar_rect.min.x + travel * phase;
                let fill_rect = egui::Rect::from_min_size(
                    egui::pos2(x, bar_rect.min.y),
                    vec2(seg_w, bar_rect.height()),
                );
                painter.rect_filled(fill_rect, CornerRadius::same(4), theme.sem_prefab);
                ui.ctx().request_repaint_after(Duration::from_millis(50));
            }
            let lbl_resp = ui.add(
                egui::Label::new(RichText::new(label).size(11.5).color(theme.text_2))
                    .truncate()
                    .sense(Sense::click()),
            );
            bar_resp.union(lbl_resp)
        })
        .inner;
    resp.on_hover_cursor(egui::CursorIcon::PointingHand)
}

fn render_layouts_menu_contents(
    ui: &mut Ui,
    state: &mut EditorState,
    layout: &mut EditorDockLayout,
) {
    for preset in LayoutPreset::ALL {
        let active = layout.active_custom_layout.is_none() && layout.active_preset == preset;
        if ui.selectable_label(active, preset.display_name()).clicked() {
            state.pending_layout_preset = Some(preset);
            ui.close();
        }
    }
    if !layout.custom_layouts.is_empty() {
        ui.separator();
        for name in layout.custom_layouts.clone() {
            let active = layout.active_custom_layout.as_deref() == Some(name.as_str());
            if ui.selectable_label(active, &name).clicked() {
                state.pending_load_custom_layout = Some(name);
                ui.close();
            }
        }
    }
    ui.separator();
    if ui.button("Save Layout...").clicked() {
        let default_name = layout
            .active_custom_layout
            .clone()
            .unwrap_or_else(|| "My Layout".into());
        state.save_layout_modal = Some(default_name);
        ui.close();
    }
    if !layout.custom_layouts.is_empty() {
        ui.menu_button("Delete Layout", |ui| {
            ui.set_min_width(140.0);
            for name in layout.custom_layouts.clone() {
                if ui.button(&name).clicked() {
                    state.pending_delete_custom_layout = Some(name);
                    ui.close();
                }
            }
        });
    }
    if layout.has_secondary_windows() {
        ui.separator();
        if ui.button("Dock All Pop-Out Windows").clicked() {
            state.pending_dock_all_windows = true;
            ui.close();
        }
    }
    ui.separator();
    if ui.button("Revert Factory Settings").clicked() {
        state.pending_reset_layout = true;
        ui.close();
    }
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
    compiled_shortcuts: &CompiledShortcutMap,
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
    render_menu_tree(ui, &tree, bridge, compiled_shortcuts);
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

fn render_menu_tree(
    ui: &mut Ui,
    node: &MenuNode,
    bridge: &EditorBridge,
    compiled_shortcuts: &CompiledShortcutMap,
) {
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
                    render_menu_tree(ui, sub, bridge, compiled_shortcuts);
                });
            }
            MenuEntry::Leaf(name, item, _) => {
                let clean_name = if item.display_label.is_empty() {
                    name
                } else {
                    item.display_label.as_str()
                };
                let sc_display =
                    compiled_shortcuts.menu_display_hint(&item.path, &item.shortcut_display);
                let clicked = if item.checked {
                    let checked_label = format!("[x] {clean_name}");
                    if sc_display.is_empty() {
                        ui.add_enabled(item.enabled, egui::Button::new(checked_label))
                            .clicked()
                    } else {
                        menu_item_shortcut(ui, &checked_label, sc_display, item.enabled)
                    }
                } else if sc_display.is_empty() {
                    ui.add_enabled(item.enabled, egui::Button::new(clean_name))
                        .clicked()
                } else {
                    menu_item_shortcut(ui, clean_name, sc_display, item.enabled)
                };
                if clicked {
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn transport_respects_edit_play_and_paused_state() {
        let bridge = EditorBridge::new(Default::default());
        let mut state = EditorState::new(Default::default());
        toggle_pause(&mut state, &bridge);
        assert!(bridge.pop_native_command().is_none());
        toggle_play(&mut state, &bridge);
        assert!(matches!(
            bridge.pop_native_command().unwrap().command,
            NativeGuiCommand::PlayEnter { .. }
        ));
        state.status.is_playing = true;
        for (paused, expected) in [
            (false, NativeGuiCommand::PlayPause),
            (true, NativeGuiCommand::PlayResume),
        ] {
            state.status.is_paused = paused;
            toggle_pause(&mut state, &bridge);
            assert_eq!(bridge.pop_native_command().unwrap().command, expected);
        }
        toggle_play(&mut state, &bridge);
        assert_eq!(
            bridge.pop_native_command().unwrap().command,
            NativeGuiCommand::PlayStop
        );
    }

    #[test]
    fn creation_helpers_keep_parent_component_and_light_type() {
        let bridge = EditorBridge::new(Default::default());
        add_component(&bridge, "Object", "Camera");
        assert_eq!(
            bridge.pop_native_command().unwrap().command,
            NativeGuiCommand::ComponentAdd {
                game_object_id: "Object".into(),
                type_name: "Camera".into()
            }
        );
        create_object_with_components(&bridge, "Source", &["AudioSource"], Some("Parent"));
        create_light_object(&bridge, "Point Light", 2, None);
        for (expected, parent, kind) in [
            ("AudioSource", Some("Parent"), None),
            ("Light", None, Some(2)),
        ] {
            let NativeGuiCommand::GameObjectCreate {
                components,
                parent_id,
                light_type,
                undo_group_name,
                ..
            } = bridge.pop_native_command().unwrap().command
            else {
                panic!()
            };
            assert_eq!(components, [expected]);
            assert_eq!(parent_id.as_deref(), parent);
            assert_eq!(light_type, kind);
            assert!(undo_group_name.is_some());
        }
        assert!(bridge.pop_native_command().is_none());
    }
}
