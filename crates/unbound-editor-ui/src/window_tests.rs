//! Drive real panel widgets with pointer input and inspect their typed bridge traffic.
use super::*;
use crate::panels::physics_occlusion_windows::*;

type Panel = fn(&mut egui::Ui, &mut EditorState, &EditorBridge);

struct Dock {
    delta: egui::TexturesDelta,
    app: EditorApp,
    show: Panel,
    width: f32,
    height: f32,
    scale: u32,
}

impl Drop for Dock {
    fn drop(&mut self) {
        self.delta.clear();
    }
}

impl Dock {
    fn new(show: Panel, width: f32, scale: u32) -> Self {
        Self {
            delta: Default::default(),
            app: fixture(),
            show,
            width,
            height: 900.,
            scale,
        }
    }

    fn draw(&mut self, events: Vec<egui::Event>) -> egui::FullOutput {
        let mut raw = input(self.scale);
        raw.screen_rect = Some(Rect::from_min_size(
            egui::Pos2::ZERO,
            vec2(self.width, self.height),
        ));
        raw.time = None;
        raw.events = events;
        let app = &mut self.app;
        let mut output = app.ctx.run_ui(raw, |ui| {
            egui::CentralPanel::default()
                .frame(egui::Frame::NONE.fill(app.state.theme.panel))
                .show(ui, |ui| {
                    (self.show)(ui, &mut app.state, &app.bridge);
                });
        });
        self.delta
            .append(std::mem::take(&mut output.textures_delta));
        output
    }

    fn stable(&mut self) -> egui::FullOutput {
        let mut out = self.draw(vec![]);
        for _ in 0..2 {
            out.append(self.draw(vec![]));
        }
        out
    }

    fn click_at(&mut self, p: egui::Pos2) {
        for pressed in [true, false] {
            self.draw(vec![
                egui::Event::PointerMoved(p),
                egui::Event::PointerButton {
                    pos: p,
                    pressed,
                    button: egui::PointerButton::Primary,
                    modifiers: egui::Modifiers::NONE,
                },
            ]);
        }
    }

    fn click(&mut self, label: &str) {
        let p = label_rect(&self.stable(), label).center();
        self.click_at(p);
    }

    fn command(&self) -> NativeGuiCommand {
        self.app
            .bridge
            .pop_native_command()
            .expect("expected edit")
            .command
    }

    fn capture(&mut self, name: &str, mut out: egui::FullOutput) {
        if let Some(dir) = std::env::var_os("UNBOUND_PANEL_CAPTURES") {
            out.textures_delta = std::mem::take(&mut self.delta);
            capture(
                &mut self.app,
                out,
                self.width as u32 * self.scale,
                self.height as u32 * self.scale,
                &std::path::PathBuf::from(dir).join(format!("{name}.png")),
            );
        }
    }
}

#[test]
fn collision_matrix_square_bounds_sparse_ids_and_both_dimensions() {
    let masks = (0..32)
        .map(|layer| json!({"layer":layer,"name":format!("Layer {layer}"),"mask":-1}))
        .collect::<Vec<_>>();
    for width in [288., 1344.] {
        for scale in [1, 2] {
            let mut d = Dock::new(show_physics_debugger, width, scale);
            d.app.state.physics_debug.active_tab = 1;
            d.app.state.physics_settings_raw = json!({"physics3d":{"layerCollisionMasks":masks},"physics2d":{"layerCollisionMasks":[
                {"layer":1,"mask":0,"name":"Water"},{"layer":31,"mask":2,"name":"Surface"},{"layer":33,"mask":0,"name":"Invalid"}]}});
            let out = d.stable();
            let cells = out
                .shapes
                .iter()
                .filter_map(|s| match &s.shape {
                    egui::Shape::Rect(r)
                        if r.fill == d.app.state.theme.selected
                            && r.rect.size() == vec2(16., 16.) =>
                    {
                        Some(r.rect)
                    }
                    _ => None,
                })
                .collect::<Vec<_>>();
            if width > 1000. {
                assert_eq!(cells.len(), 528);
            } else {
                assert!(!cells.is_empty() && cells.len() < 528);
            }
            let first = cells[0].center();
            if width > 1000. && scale == 1 {
                d.capture("matrix", out);
            }
            let hover = d.draw(vec![egui::Event::PointerMoved(first)]);
            for expected in [vec2(784., 20.), vec2(20., 660.)] {
                assert!(hover.shapes.iter().any(|s| matches!(&s.shape,egui::Shape::Rect(r)
                    if r.fill==d.app.state.theme.hover && r.rect.contains(first) && r.rect.size()==expected)));
            }
            d.click_at(first);
            assert_eq!(
                d.command(),
                NativeGuiCommand::PhysicsSettingsSet {
                    patch: json!({"physics3d":{"layerCollisions":[{"layerA":0,"layerB":31,"collide":false}]}})
                }
            );
            d.click("2D Physics");
            d.click_at(first);
            assert_eq!(
                d.command(),
                NativeGuiCommand::PhysicsSettingsSet {
                    patch: json!({"physics2d":{"layerCollisions":[{"layerA":1,"layerB":31,"collide":true}]}})
                }
            );
            for (button, value) in [("Enable All", true), ("Disable All", false)] {
                d.click(button);
                let NativeGuiCommand::PhysicsSettingsSet { patch } = d.command() else {
                    panic!()
                };
                assert_eq!(
                    patch["physics2d"]["layerCollisions"],
                    json!([
                    {"layerA":1,"layerB":1,"collide":value},{"layerA":1,"layerB":31,"collide":value},{"layerA":31,"layerB":31,"collide":value}])
                );
            }
            assert!(d.app.bridge.pop_native_command().is_none());
        }
    }
}

#[test]
fn package_sources_follow_the_project_and_refresh_without_stale_categories() {
    use crate::panels::build_packages_validator::show_package_manager;
    for width in [288., 576., 1344.] {
        for scale in [1, 2] {
            let mut d = Dock::new(show_package_manager, width, scale);
            d.app.apply_native_response(NativeGuiResponse::PackagesList{data:json!({"packages":[
                {"name":"tools","source":"git","direct":true,"version":"1.8.4"},
                {"name":"geometry","source":"local","direct":false,"version":"file:../geometry"},
                {"name":"terrain","source":"builtin","direct":true,"isBuiltInModule":false},
                {"name":"core","source":"builtin","direct":true,"isBuiltInModule":true}
            ]})});
            let out = d.stable();
            let names = collect_shape_texts(&out);
            for text in [
                "In Project   3",
                "Direct   2",
                "Terrain",
                "Indirect   1",
                "Git   1",
                "Local   1",
                "Tools",
                "Geometry",
            ] {
                label_rect(&out, text);
            }
            for text in [
                "Unity Registry",
                "My Assets",
                "Services",
                "Built-in",
                "Core",
            ] {
                assert!(!names.iter().any(|s| s.contains(text)));
            }
            if width > 1000. && scale == 1 {
                d.capture("packages", out);
            }
            d.click("Local   1");
            let filtered = d.stable();
            label_rect(&filtered, "Geometry");
            assert!(!collect_shape_texts(&filtered).iter().any(|s| s == "Tools"));
            d.click("Refresh");
            assert!(matches!(
                d.app.bridge.pop_native_read(),
                Some(NativeGuiRequest::PackagesList)
            ));
            d.app
                .apply_native_response(NativeGuiResponse::PackagesList {
                    data: json!({"packages":[{"name":"tools","direct":true,"source":"git"}]}),
                });
            let refreshed = d.stable();
            label_rect(&refreshed, "Tools");
            assert!(
                !collect_shape_texts(&refreshed)
                    .iter()
                    .any(|s| s.contains("Local"))
            );
        }
    }
}

#[test]
fn validator_run_filter_and_select_focus() {
    let mut d = Dock::new(
        crate::panels::build_packages_validator::show_scene_validator,
        960.,
        1,
    );
    let roots = &mut d.app.state.scenes[0].roots;
    roots[3].path = "/Player".into();
    roots[0].path = "/Cameras/Player".into();
    d.click("Run Validation");
    assert!(matches!(
        d.app.bridge.pop_native_read(),
        Some(NativeGuiRequest::SceneValidate)
    ));
    d.app.apply_native_response(NativeGuiResponse::SceneValidate{report:json!({"errorCount":1,"issues":[
        {"severity":"error","objectPath":"Player","code":"Missing","message":"Missing script"}
    ]})});
    d.click("Warnings (0)");
    label_rect(&d.stable(), "No issues match the selected severity filter.");
    d.click("Errors (1)");
    let out = d.stable();
    let issue = label_rect(&out, "Issue");
    let object = label_rect(&out, "Object");
    assert!(object.left() - issue.left() > 260.);
    assert!((label_rect(&out, "Player").left() - object.left()).abs() < 1.);
    assert!((label_rect(&out, "Missing script").left() - issue.left()).abs() < 1.);
    d.click("Missing script");
    assert!(matches!(d.command(),NativeGuiCommand::EditorSelectionSet{ids,..} if ids==["Player"]));
    assert!(
        matches!(d.command(),NativeGuiCommand::EditorCameraFocus{target_id:Some(id)} if id=="Player")
    );
}

#[test]
fn profiler_shared_scrub_bounds_empty_partial_live_and_rolling_history() {
    for width in [288., 480., 768., 1344.] {
        for scale in [1, 2] {
            let mut d = Dock::new(crate::panels::unity_windows::show_profiler, width, scale);
            let mut out = d.stable();
            label_rect(&out, "No samples recorded");
            for i in 0..5 {
                d.app.state.profiler_history.push_back(ProfilerSample {
                    detailed: true,
                    frame_ms: 16.,
                    rendering_ms: 4. + i as f32,
                    scripts_ms: 3.,
                    physics_ms: 1.,
                    ..Default::default()
                });
            }
            out.append(d.stable());
            let mesh = out
                .shapes
                .iter()
                .find_map(|s| match &s.shape {
                    egui::Shape::Mesh(m) if m.vertices.len() == 10 => Some(m.calc_bounds()),
                    _ => None,
                })
                .expect("stacked CPU area");
            assert!(
                mesh.right() > width - 24. && mesh.left() >= 130. && mesh.width() > width - 268.,
                "{mesh:?}"
            );
            if width == 1344. && scale == 1 {
                d.capture("profiler", out);
            }
            d.click_at(mesh.left_center() + vec2(1., 0.));
            assert_eq!(d.app.state.profiler_selected_idx, Some(0));
            d.click_at(mesh.center());
            assert_eq!(d.app.state.profiler_selected_idx, Some(2));
            d.click("Current");
            assert_eq!(d.app.state.profiler_selected_idx, None);
            d.click("Clear");
            assert!(d.app.state.profiler_history.is_empty());
        }
    }
}

#[test]
fn profiler_keeps_pinned_sample_when_oldest_expires_and_stops_recording() {
    use crate::state::RuntimeStatsData;
    let mut d = Dock::new(crate::panels::unity_windows::show_profiler, 1344., 1);
    let push = |d: &mut Dock, n| {
        d.app
            .apply_native_response(NativeGuiResponse::RuntimeStats {
                stats: RuntimeStatsData {
                    frame_count: n,
                    ..Default::default()
                },
            })
    };
    for i in 0..240 {
        push(&mut d, i);
    }
    d.app.state.profiler_selected_idx = Some(76);
    push(&mut d, 240);
    assert_eq!(d.app.state.profiler_selected_idx, Some(75));
    assert_eq!(d.app.state.profiler_history[75].frame_count, 76);
    d.click("● Record");
    push(&mut d, 241);
    assert_eq!(
        d.app.state.profiler_history.back().unwrap().frame_count,
        240
    );
    d.click("Hierarchy");
    label_rect(&d.stable(), "Overview");
    d.click("Deep Profile");
    assert!(!d.app.state.profiler_deep_profile);
    d.click("Live");
    assert_eq!(d.app.state.profiler_selected_idx, None);
}

use crate::panels::unity_windows::*;

impl Dock {
    fn core(show: Panel) -> Self {
        let mut d = Self::new(show, 1344., 1);
        seed_core_windows(&mut d.app);
        d
    }

    fn field(&mut self, label: &str) {
        let out = self.stable();
        let anchor = label_rect(&out, label).left_center();
        self.click_at(anchor + vec2(240., 0.));
    }

    fn key(&mut self, key: egui::Key) {
        for pressed in [true, false] {
            self.draw(vec![egui::Event::Key {
                key,
                physical_key: None,
                pressed,
                repeat: false,
                modifiers: egui::Modifiers::NONE,
            }]);
        }
    }
}

#[test]
fn lighting_generation_environment_and_settings_edit_the_expected_fields() {
    let mut d = Dock::core(show_lighting);
    d.click("Scene");
    d.field("Baked Global Illumination");
    assert!(matches!(
        d.command(),
        NativeGuiCommand::LightingSettingsSet {
            baked_gi: Some(false),
            ..
        }
    ));
    d.field("Realtime Global Illumination");
    assert!(matches!(
        d.command(),
        NativeGuiCommand::LightingSettingsSet {
            realtime_gi: Some(true),
            ..
        }
    ));
    d.field("Ambient Occlusion");
    assert!(matches!(
        d.command(),
        NativeGuiCommand::LightingSettingsSet {
            ambient_occlusion: Some(false),
            ..
        }
    ));
    d.click("Clear Baked Data");
    assert_eq!(d.command(), NativeGuiCommand::LightingClear);
    d.click("Generate Lighting");
    assert_eq!(d.command(), NativeGuiCommand::LightingBake);
    d.click("Environment");
    d.field("Fog");
    assert_eq!(
        d.command(),
        NativeGuiCommand::RenderSettingsSet {
            patch: json!({"fog":true})
        }
    );
}

#[test]
fn navigation_and_occlusion_static_flags_are_independent() {
    for (show, tab, controls) in [
        (
            show_navigation as Panel,
            1,
            [("Navigation Static", 8), ("Generate OffMeshLinks", 32)],
        ),
        (
            show_occlusion_culling as Panel,
            0,
            [("Occluder Static", 2), ("Occludee Static", 16)],
        ),
    ] {
        let mut d = Dock::core(show);
        d.app.state.selected_ids = vec!["Player".into(), "Child".into()];
        d.app.state.nav_state.active_tab = tab;
        d.app.state.occlusion_state.active_tab = tab;
        for (label, mask) in controls {
            for clear in [false, true] {
                d.app
                    .state
                    .inspected_transform
                    .as_mut()
                    .unwrap()
                    .static_flags_and = if clear { mask } else { 0 };
                d.field(label);
                let NativeGuiCommand::MultiGameObjectModify {
                    ids,
                    static_flags_set_mask,
                    static_flags_clear_mask,
                    apply_to_children,
                    ..
                } = d.command()
                else {
                    panic!()
                };
                assert_eq!(ids, ["Player", "Child"]);
                assert_eq!(
                    (static_flags_set_mask, static_flags_clear_mask),
                    if clear { (0, mask) } else { (mask, 0) }
                );
                assert!(!apply_to_children);
            }
        }
    }
}

#[test]
fn debug_overlay_and_occlusion_bake_clear_create_and_visualize() {
    let mut d = Dock::core(show_physics_debugger);
    for (label, hidden) in [("Show All", false), ("Hide All", true)] {
        d.click(label);
        assert!(
            matches!(d.command(),NativeGuiCommand::EditorCameraSet{patch} if patch.physics_debug_flags.is_some_and(|v|(v==0)==hidden))
        );
    }
    let mut d = Dock::core(show_occlusion_culling);
    d.app.state.occlusion_state.active_tab = 1;
    d.app.state.occlusion_state.smallest_occluder = 18.;
    d.click("Set Default Parameters");
    d.click("Bake");
    assert_eq!(
        d.command(),
        NativeGuiCommand::OcclusionBake {
            smallest_occluder: 5.,
            smallest_hole: 0.25,
            backface_threshold: 100.
        }
    );
    d.click("Clear");
    assert_eq!(d.command(), NativeGuiCommand::OcclusionClear);
    d.app.state.occlusion_state.show_visualization = false;
    d.click("Visualization");
    assert!(
        matches!(d.command(),NativeGuiCommand::EditorCameraSet{patch} if patch.show_occlusion==Some(true))
    );
    d.field("Visualize Occlusion");
    assert!(
        matches!(d.command(),NativeGuiCommand::EditorCameraSet{patch} if patch.show_occlusion==Some(false))
    );
    d.click("Object");
    d.click("+ Create Occlusion Area");
    assert!(matches!(
        d.command(),
        NativeGuiCommand::GameObjectCreate { .. }
    ));
}

#[test]
fn navigation_bake_clear_and_visualization_use_panel_settings() {
    let mut d = Dock::core(show_navigation);
    d.app.state.nav_agent_radius = 0.72;
    d.click("Bake");
    assert!(matches!(
        d.command(),
        NativeGuiCommand::EditorCameraSet { .. }
    ));
    assert!(
        matches!(d.command(),NativeGuiCommand::NavMeshBake{agent_radius,..} if agent_radius==0.72)
    );
    d.click("Clear");
    assert_eq!(d.command(), NativeGuiCommand::NavMeshClear);
    d.click("Show NavMesh");
    assert!(matches!(
        d.command(),
        NativeGuiCommand::EditorCameraSet { .. }
    ));
}

#[test]
fn mixer_strip_controls_snapshot_and_source_targeting() {
    let mut d = Dock::core(show_audio_mixer);
    d.click("Mute");
    assert!(matches!(
        d.command(),
        NativeGuiCommand::AudioMixerMasterSet {
            paused: Some(true),
            ..
        }
    ));
    d.click("Reset Master");
    assert_eq!(
        d.command(),
        NativeGuiCommand::AudioMixerMasterSet {
            volume_db: Some(0.),
            paused: Some(false)
        }
    );
    for (label, expected) in [
        ("M", (true, false, false)),
        ("S", (true, true, false)),
        ("B", (true, true, true)),
    ] {
        d.click(label);
        let NativeGuiCommand::AudioMixerGroupSet {
            group_path,
            muted,
            solo,
            bypass_effects,
            ..
        } = d.command()
        else {
            panic!()
        };
        assert_eq!(group_path, "Master/SFX");
        assert_eq!(
            (muted.unwrap(), solo.unwrap(), bypass_effects.unwrap()),
            expected
        );
    }
    d.click("Default");
    assert!(
        matches!(d.command(),NativeGuiCommand::AudioMixerSnapshotSet{snapshot,..} if snapshot=="Default")
    );
    d.click("Focus");
    assert_eq!(
        d.command(),
        NativeGuiCommand::EditorCameraFocus {
            target_id: Some("Audio".into())
        }
    );
}

#[test]
fn animation_loop_preview_and_add_delete_keys_preserve_binding_and_order() {
    let mut d = Dock::core(show_animation);
    d.app.state.animation_clip_path = "Assets/Walk.anim".into();
    d.app.apply_native_response(NativeGuiResponse::AnimationClip {
        path: d.app.state.animation_clip_path.clone(),
        data: json!({
            "name":"Walk","length":1.0,"sampleRate":60.0,"loopTime":false,
            "curves":[{"relativePath":"Root","componentType":"Transform","propertyName":"m_LocalPosition.x",
                        "keys":[{"time":0.0,"value":0.0},{"time":1.0,"value":1.0}]}]
        }),
    });
    d.app.state.active_selection_id = Some("Player".into());
    d.click("Loop");
    assert!(
        matches!(d.command(),NativeGuiCommand::AnimationClipSetCurve{patch,..} if patch["loopTime"]==true)
    );
    d.click("Preview");
    assert!(
        matches!(d.command(),NativeGuiCommand::AnimationPreviewSample{go_id,active:true,..} if go_id=="Player")
    );
    d.click("Preview ON");
    assert!(matches!(
        d.command(),
        NativeGuiCommand::AnimationPreviewSample { active: false, .. }
    ));
    let out = d.stable();
    d.capture("animation", out);
    d.app.state.animation_playhead = 0.5;
    d.click("+ Add Key at Playhead");
    let NativeGuiCommand::AnimationClipSetCurve { patch, path } = d.command() else {
        panic!()
    };
    assert_eq!(path, "Assets/Walk.anim");
    assert_eq!(patch["relativePath"], "Root");
    assert_eq!(patch["keys"][1]["time"], 0.5);
    let start = label_rect(&d.stable(), "0.00s").left_center();
    let key_y = label_rect(&d.stable(), "Root: Transform.m_LocalPosition.x")
        .center()
        .y;
    d.click_at(pos2(start.x, key_y));
    assert_eq!(d.app.state.animation_selected_key, Some((0, 0)));
    d.click("Delete Selected Key");
    assert!(
        matches!(d.command(),NativeGuiCommand::AnimationClipSetCurve{patch,..} if patch["keys"].as_array().unwrap().len()==1)
    );
}

#[test]
fn audio_preview_transport_routes_the_selected_clip() {
    const PATH: &str = "Assets/Sound.wav";
    let mut d = Dock::new(
        |ui, s, b| crate::panels::preview_pane::show(ui, s, b, &s.theme.clone(), PATH, 640.),
        480.,
        2,
    );
    d.app.state.asset_preview.expanded = true;
    d.app.state.asset_preview.audio_playback.path = PATH.into();
    for (label, code) in [
        ("Play", 1),
        ("Pause", 4),
        ("Resume", 4),
        ("Loop", 3),
        ("Stop", 2),
    ] {
        let audio = &mut d.app.state.asset_preview.audio_playback;
        audio.is_playing = label == "Pause";
        audio.is_paused = label == "Resume";
        d.click(label);
        let Some(NativeGuiRequest::AudioPreviewPlayStop { action, path, .. }) =
            d.app.bridge.pop_native_read()
        else {
            panic!("missing {label}")
        };
        assert_eq!(action, code);
        assert_eq!(path.as_deref(), (code != 2).then_some(PATH));
    }
}

fn shortcuts(ui: &mut egui::Ui, s: &mut EditorState, _: &EditorBridge) {
    crate::panels::preferences::shortcuts_panel(ui, s, |_| Ok(()));
}

#[test]
fn shortcuts_key_filter_and_conflict_reassignment_at_both_densities() {
    use crate::panels::preferences::PendingRebindCapture;
    use crate::shortcuts::{ShortcutChord, ShortcutKey};
    for width in [288., 1344.] {
        for scale in [1, 2] {
            let mut d = Dock::new(shortcuts, width, scale);
            let out = d.stable();
            let q = label_rect(&out, "Q");
            let w = label_rect(&out, "W");
            assert!(q.right() < w.left() && (q.center().y - w.center().y).abs() < 1.);
            d.click_at(w.center());
            assert_eq!(
                d.app.state.shortcuts_ui.selected_key_filter,
                Some(ShortcutKey::W)
            );
            d.click("Clear");
            assert_eq!(d.app.state.shortcuts_ui.selected_key_filter, None);
            d.app.state.shortcuts_ui.capturing = Some(PendingRebindCapture {
                command_id: "Tools/Rotate".into(),
                display_name: "Rotate".into(),
                default_chord: Some(ShortcutChord::key(ShortcutKey::E)),
            });
            d.key(egui::Key::W);
            assert!(d.app.state.shortcuts_ui.pending_conflict.is_some());
            d.click("Reassign");
            assert!(d.app.state.shortcuts_ui.pending_conflict.is_none());
            let compiled = &d.app.state.shortcuts_compiled;
            assert_eq!(compiled.conflict_count(), 0);
            let bound = compiled.commands_for_key(ShortcutKey::W, false, false, false, false);
            assert_eq!(bound.len(), 1);
            assert_eq!(bound[0].command_id, "Tools/Rotate");
        }
    }
}

#[test]
fn native_window_capture_and_layout_matrix() {
    for (name, panel, landmark) in [
        ("shortcuts", shortcuts as Panel, "Profile:"),
        ("lighting", show_lighting, "Lighting"),
        ("physics", show_physics_debugger, "Physics Debugger"),
        ("occlusion", show_occlusion_culling, "Occlusion Culling"),
        ("mixer", show_audio_mixer, "Audio Mixer"),
        ("navigation", show_navigation, "Navigation"),
        ("explorer", show_light_explorer, "Light Explorer"),
        ("profiler-history", show_profiler, "CPU Usage"),
        (
            "preferences",
            crate::panels::preferences::show_preferences,
            "General",
        ),
        (
            "settings",
            crate::panels::project_settings::show,
            "Tags and Layers",
        ),
        ("build", crate::panels::build_profiles::show, "Scene List"),
        ("search", crate::panels::search::show_panel, "All"),
    ] {
        for width in [288., 480., 768., 1344.] {
            for scale in [1, 2] {
                let mut d = Dock::new(panel, width, scale);
                seed_core_windows(&mut d.app);
                let out = d.stable();
                assert!(
                    out.shapes.iter().any(|s| match &s.shape {
                        egui::Shape::Text(t) if t.galley.text() == landmark => {
                            let rect = Rect::from_min_size(t.pos, t.galley.size());
                            !t.galley.elided
                                && s.clip_rect.expand(1.).contains_rect(rect)
                                && rect.right() <= width + 1.
                        }
                        _ => false,
                    }),
                    "{name} at {width} x {scale}: {landmark} not visible in {:?}",
                    collect_shape_texts(&out)
                );
                assert!(
                    out.shapes.iter().all(|s| s.clip_rect.is_finite()
                        && s.clip_rect.left() >= -1.
                        && s.clip_rect.right() <= width + 1.),
                    "{name} at {width}"
                );
                if width == 1344. && scale == 2 {
                    d.capture(name, out);
                }
            }
        }
    }
}

#[test]
fn preferences_apply_live_and_save_only_changed_values() {
    use crate::panels::preferences::{PreferencesSection, preferences_panel};
    let mut d = Dock::new(|ui, s, b| preferences_panel(ui, s, b, |_| Ok(())), 1344., 1);
    let before = d.app.state.preferences.general.apply_playmode_tint;
    d.field("Apply Playmode Tint");
    assert_eq!(d.app.state.preferences.general.apply_playmode_tint, !before);
    d.app.state.preferences_ui.active_section = PreferencesSection::SceneView;
    let before = d.app.state.preferences.scene_view.camera_easing;
    d.field("Camera Easing");
    assert_eq!(d.app.state.preferences.scene_view.camera_easing, !before);
}

#[test]
fn project_settings_tags_layers_and_exact_physics_sections() {
    use crate::state::ProjectSettingsSection::*;
    let mut d = Dock::new(crate::panels::project_settings::show, 1344., 1);
    d.app.state.settings_active_section = TagsAndLayers;
    d.app.state.new_tag_input = "  Portal ".into();
    d.app.state.tags_layers_raw = json!({"tags":{"custom":["Checkpoint"]}});
    d.click("+ Add Tag");
    assert_eq!(
        d.command(),
        NativeGuiCommand::TagsLayersSet {
            patch: json!({"tags":{"add":["Portal"]}})
        }
    );
    assert!(d.app.state.new_tag_input.is_empty());
    d.click("Remove");
    assert_eq!(
        d.command(),
        NativeGuiCommand::TagsLayersSet {
            patch: json!({"tags":{"remove":["Checkpoint"]}})
        }
    );
    d.field("User Layer 8");
    d.draw(vec![egui::Event::Text("Terrain".into())]);
    d.key(egui::Key::Enter);
    assert_eq!(
        d.command(),
        NativeGuiCommand::TagsLayersSet {
            patch: json!({"layers":{"set":[{"index":8,"name":"Terrain"}]}})
        }
    );
    for (section, key, specific, label) in [
        (
            Physics,
            "physics3d",
            "queriesHitBackfaces",
            "Queries Hit Backfaces",
        ),
        (
            Physics2D,
            "physics2d",
            "queriesStartInColliders",
            "Queries Start In Colliders",
        ),
    ] {
        d.app.state.settings_active_section = section;
        d.app.state.physics_settings_raw =
            json!({key:{"autoSyncTransforms":false,"queriesHitTriggers":false,specific:false}});
        for (name, property) in [
            (label, specific),
            ("Auto Sync Transforms", "autoSyncTransforms"),
            ("Queries Hit Triggers", "queriesHitTriggers"),
        ] {
            d.field(name);
            assert_eq!(
                d.command(),
                NativeGuiCommand::PhysicsSettingsSet {
                    patch: json!({key:{property:true}})
                }
            );
        }
        d.app.state.status.is_playing = true;
        d.field("Auto Sync Transforms");
        assert!(d.app.bridge.pop_native_command().is_none());
        d.app.state.status.is_playing = false;
    }
}

#[test]
fn quality_controls_and_graphics_emit_single_field_changes() {
    use crate::state::ProjectSettingsSection::*;
    let mut d = Dock::new(crate::panels::project_settings::show, 1344., 1);
    d.app.state.settings_active_section = Quality;
    d.app.state.quality_settings_raw = json!({"levelNames":["Low","High"],"currentLevelIndex":0,"settings":{"softParticles":false,"realtimeReflectionProbes":true}});
    for (name, expected) in [
        ("Soft Particles", json!({"softParticles":true})),
        (
            "Realtime Reflection Probes",
            json!({"realtimeReflectionProbes":false}),
        ),
    ] {
        d.field(name);
        assert_eq!(
            d.command(),
            NativeGuiCommand::QualitySettingsSet { patch: expected }
        );
    }
    for (name, choice, patch) in [
        ("Shadows", "HardOnly", json!({"shadows":"HardOnly"})),
        (
            "Shadow Resolution",
            "VeryHigh",
            json!({"shadowResolution":"VeryHigh"}),
        ),
        (
            "Shadow Cascades",
            "4 Cascade(s)",
            json!({"shadowCascades":4}),
        ),
        (
            "VSync Count",
            "Every Second V Blank",
            json!({"vSyncCount":2}),
        ),
        (
            "Anti Aliasing",
            "4x Multi Sampling",
            json!({"antiAliasing":4}),
        ),
        (
            "Anisotropic Textures",
            "ForceEnable",
            json!({"anisotropicFiltering":"ForceEnable"}),
        ),
    ] {
        d.field(name);
        d.click(choice);
        assert_eq!(d.command(), NativeGuiCommand::QualitySettingsSet { patch });
    }
    d.app.state.settings_active_section = Graphics;
    d.app.state.render_settings_raw = json!({"fog":false});
    d.field("Fog Enabled");
    assert_eq!(
        d.command(),
        NativeGuiCommand::RenderSettingsSet {
            patch: json!({"fog":true})
        }
    );
}

#[test]
fn explorer_selects_and_frames_the_object_not_the_component() {
    let mut d = Dock::core(show_light_explorer);
    for (i, name, id) in [
        (0, "Directional Light", "Directional Light"),
        (1, "Hall Probe", "Probe1"),
        (2, "Room Probes", "LPG1"),
        (3, "Neon Lamp", "Lamp"),
    ] {
        d.app.ctx.data_mut(|data| {
            data.insert_temp(egui::Id::NULL.with("light_explorer_filter_tab"), i as usize)
        });
        d.click(name);
        assert!(matches!(d.command(),NativeGuiCommand::EditorSelectionSet{ids,..} if ids==[id]));
        d.click("Focus");
        assert_eq!(
            d.command(),
            NativeGuiCommand::EditorCameraFocus {
                target_id: Some(id.into())
            }
        );
    }
}

#[test]
fn asset_inspectors_stage_revert_and_apply_each_payload_kind() {
    use unbound_runtime::editor_gui_ubi1::{
        ImporterApplyAction, NativeImporterData, NativeImporterPayload as Payload,
    };
    for (kind, label, payload) in [
        (
            "Texture",
            "sRGB (Color Texture)",
            Payload::Texture(Default::default()),
        ),
        (
            "Model",
            "Import Cameras",
            Payload::Model(Default::default()),
        ),
        ("Audio", "Force To Mono", Payload::Audio(Default::default())),
        (
            "Material",
            "Enable GPU Instancing",
            Payload::Material(Default::default()),
        ),
        (
            "Asmdef",
            "Allow 'unsafe' Code",
            Payload::Asmdef(Default::default()),
        ),
    ] {
        let mut d = Dock::new(
            |ui, s, b| {
                crate::panels::asset_inspectors::show_specialized_asset_inspector(
                    ui,
                    s,
                    b,
                    &s.theme.clone(),
                    "Assets/Item",
                );
                if crate::panels::asset_inspectors::has_staged_settings(s, "Assets/Item") {
                    crate::panels::asset_inspectors::show_revert_apply_bar(
                        ui,
                        s,
                        b,
                        &s.theme.clone(),
                        "Assets/Item",
                    );
                }
            },
            768.,
            1,
        );
        let clean = NativeImporterData {
            asset_path: "Assets/Item".into(),
            importer_type: kind.into(),
            payload,
            ..Default::default()
        };
        d.app.state.inspected_importer_clean = Some(clean.clone());
        d.app.state.inspected_importer_draft = Some(clean.clone());
        d.field(label);
        let draft = d.app.state.inspected_importer_draft.clone().unwrap();
        assert_ne!(draft, clean, "{kind}");
        d.click("Revert");
        assert_eq!(d.app.state.inspected_importer_draft.as_ref(), Some(&clean));
        assert!(d.app.bridge.pop_native_command().is_none());
        d.field(label);
        d.click("Apply");
        assert_eq!(
            d.command(),
            NativeGuiCommand::ImporterApply {
                data: draft,
                action: ImporterApplyAction::Apply
            }
        );
        assert!(d.app.state.asset_preview.dirty);
        if kind == "Model" {
            let draft = d.app.state.inspected_importer_draft.as_mut().unwrap();
            let Payload::Model(model) = &mut draft.payload else {
                panic!()
            };
            model.material_import_mode = 1;
            model.embedded_materials.push("Body".into());
            model.extract_folder = "Assets/Materials".into();
            let expected = draft.clone();
            d.click("Materials");
            for (label, action) in [
                (
                    "Extract Materials...",
                    ImporterApplyAction::ExtractMaterials,
                ),
                ("Extract Textures...", ImporterApplyAction::ExtractTextures),
            ] {
                d.click(label);
                assert_eq!(
                    d.command(),
                    NativeGuiCommand::ImporterApply {
                        data: expected.clone(),
                        action
                    }
                );
            }
        }
        if kind == "Material" {
            d.app.state.inspected_importer_clean = Some(clean.clone());
            d.app.state.inspected_importer_draft = Some(clean);
            d.app
                .state
                .shader_catalog
                .push(unbound_runtime::editor_gui_ubi1::NativeShaderInfo {
                    name: "Unlit/Color".into(),
                    supported: true,
                    hidden: false,
                });
            d.click("None (Select Shader...)");
            d.click("Unlit/Color");
            assert_eq!(
                d.command(),
                NativeGuiCommand::MaterialSetShader {
                    path: "Assets/Item".into(),
                    shader_name: "Unlit/Color".into()
                }
            );
            assert!(d.app.state.inspected_importer_clean.is_none());
            assert!(d.app.state.inspected_importer_draft.is_none());
        }
        assert!(d.app.bridge.pop_native_command().is_none());
    }
}

#[test]
fn quick_search_selects_scene_object_then_clears_selection_for_open_scene() {
    let mut d = Dock::new(crate::panels::search::show_panel, 768., 1);
    d.app.state.quick_search_filter = "Hierarchy".into();
    d.app.state.quick_search_query = "Player".into();
    d.click("Player");
    assert!(matches!(d.command(),NativeGuiCommand::EditorSelectionSet{ids,..} if ids==["Player"]));
    assert_eq!(
        d.command(),
        NativeGuiCommand::EditorCameraFocus {
            target_id: Some("Player".into())
        }
    );
    d.app.state.quick_search_filter = "Assets".into();
    d.app.state.quick_search_query = "Main.unity".into();
    d.click("Assets/Gameplay/Main.unity");
    assert!(matches!(
        d.command(),
        NativeGuiCommand::EditorSelectionSet { clear: true, .. }
    ));
    assert_eq!(
        d.command(),
        NativeGuiCommand::SceneOpen {
            path: "Assets/Gameplay/Main.unity".into(),
            mode: "Single".into()
        }
    );
}

#[test]
fn build_scene_list_add_reorder_and_remove_use_paths_and_skip_duplicates() {
    let mut d = Dock::new(crate::panels::build_profiles::show, 1344., 1);
    d.app = profile_fixture(EditorTab::BuildSettings);
    d.app.state.scenes[0].path = "Assets/Intro.unity".into();
    d.click("Add Open Scenes");
    assert_eq!(
        d.command(),
        NativeGuiCommand::BuildSettingsSet {
            patch: json!({"add":["Assets/Intro.unity"]})
        }
    );
    d.app.state.scenes[0].path = "Assets/Scenes/Main.unity".into();
    d.click("Add Open Scenes");
    assert!(d.app.bridge.pop_native_command().is_none());
    let out = d.stable();
    let anchor = label_rect(&out, "1").center();
    for (i,patch) in [
        json!({"reorder":["Assets/Scenes/Main.unity","Assets/Scenes/Intro.unity","Assets/Scenes/Test.unity"]}),
        json!({"reorder":["Assets/Scenes/Intro.unity","Assets/Scenes/Test.unity","Assets/Scenes/Main.unity"]}),
        json!({"remove":["Assets/Scenes/Main.unity"]})
    ].into_iter().enumerate() {
        d.click_at(anchor+vec2(27.*(i+1) as f32,0.));
        assert_eq!(d.command(),NativeGuiCommand::BuildSettingsSet{patch});
    }
}

#[test]
fn console_actions_clear_selection_and_sync_error_pause() {
    let mut d = Dock::new(crate::panels::console::show, 1344., 1);
    let old = d.app.state.console_error_pause;
    d.click("Error Pause");
    assert!(
        matches!(d.command(),NativeGuiCommand::EditorCameraSet{patch} if patch.console_error_pause==Some(!old))
    );
    let old = d.app.state.console_collapse;
    d.click("Collapse");
    assert_eq!(d.app.state.console_collapse, !old);
    d.click("Clear");
    assert!(d.app.state.console_entries.is_empty());
    assert!(d.app.state.console_selected_seq.is_none());
}

#[test]
fn preview_header_controls_canvas_and_footer_fit_reserved_space() {
    for height in [96., 220.] {
        for scale in [1, 2] {
            let mut d = Dock::new(
                |ui, s, b| {
                    crate::panels::preview_pane::show(
                        ui,
                        s,
                        b,
                        &s.theme.clone(),
                        "Assets/Map.png",
                        600.,
                    )
                },
                288.,
                scale,
            );
            d.height = height;
            d.app.state.asset_preview.expanded = true;
            d.app.state.asset_preview.height = height;
            d.app.state.asset_preview.info.mip_count = 8;
            let out = d.stable();
            let title = label_rect(&out, "Map.png");
            let button = label_rect(&out, "RGBA");
            assert!(button.left() >= 9., "channel control {button:?}");
            let mut mip_visible = false;
            for shape in &out.shapes {
                if let egui::Shape::Text(t) = &shape.shape {
                    let r = Rect::from_min_size(t.pos, t.galley.size());
                    if (button.center().y - r.center().y).abs() < 6. {
                        mip_visible |= t.galley.text().starts_with("Mip");
                        assert!(
                            r.left() >= 9. && r.right() <= d.width - 9.,
                            "{} at {r:?}",
                            t.galley.text()
                        );
                    }
                }
            }
            assert!(
                mip_visible,
                "missing mip control in {:?}",
                collect_shape_texts(&out)
            );
            assert!(out.shapes.iter().all(|s| match &s.shape {
                egui::Shape::Rect(r) if r.rect.intersects(button) && r.rect.height() <= 24. =>
                    r.rect.left() >= 0.,
                _ => true,
            }));
            assert!(title.bottom() <= button.top() && button.bottom() < height - 16.);
            let canvas = label_rect(&out, "Rendering GPU preview...");
            assert!(canvas.top() > button.bottom() && canvas.bottom() <= height);
            if height > 100. {
                let footer = label_rect(&out, "Texture Preview");
                assert!(
                    footer.left() >= 8. && footer.right() <= d.width - 8.,
                    "footer {footer:?}"
                );
                assert!(footer.bottom() <= height && footer.top() > button.bottom() + 80.);
            }
            if height > 100. && scale == 2 {
                d.capture("preview", out);
            }
            d.click("R");
            assert_eq!(d.app.state.asset_preview.channel_mask, 2);
            d.click("Map.png");
            assert!(!d.app.state.asset_preview.expanded);
        }
    }
}

impl Dock {
    fn drag(&mut self, from: egui::Pos2, to: egui::Pos2) {
        let button = |pos, pressed| egui::Event::PointerButton {
            pos,
            button: egui::PointerButton::Primary,
            pressed,
            modifiers: egui::Modifiers::NONE,
        };
        self.draw(vec![egui::Event::PointerMoved(from), button(from, true)]);
        for pos in [from.lerp(to, 0.4), to] {
            self.draw(vec![egui::Event::PointerMoved(pos)]);
            assert!(
                self.app.bridge.pop_native_command().is_none(),
                "edit before release"
            );
        }
        self.draw(vec![button(to, false)]);
    }
}

fn keyed_clip() -> Dock {
    let mut d = Dock::core(show_animation);
    d.app.state.animation_clip_path = "Assets/Move.anim".into();
    d.app.apply_native_response(NativeGuiResponse::AnimationClip {
        path: d.app.state.animation_clip_path.clone(),
        data: json!({
            "name":"Move","length":1.0,"sampleRate":30.0,
            "curves":[{"relativePath":"Root","componentType":"Transform","propertyName":"m_LocalPosition.x",
              "keys":[{"time":0.0,"value":2.0,"inTangent":1.5,"outTangent":3.0,"weightedMode":"Out","inWeight":0.0,"outWeight":0.5},
                      {"time":1.0,"value":4.0,"inTangent":0.5,"outTangent":-1.0,"weightedMode":"In","inWeight":0.25,"outWeight":0.0}]}]
        }),
    });
    d
}

#[test]
fn sheet_drag_uses_pressed_key_preserves_handles_and_ignores_empty_drag() {
    let mut d = keyed_clip();
    let out = d.stable();
    let mut diamonds = out.shapes.iter().filter_map(|s| match &s.shape {
        egui::Shape::Path(path)
            if path.closed
                && path.points.len() == 4
                && (path.points[0].y - path.points[2].y).abs() == 9. =>
        {
            Some(path.points[0].lerp(path.points[2], 0.5))
        }
        _ => None,
    });
    let first = diamonds.next().unwrap();
    let last = diamonds.next().unwrap();
    assert!(
        (first.y
            - label_rect(&out, "Root: Transform.m_LocalPosition.x")
                .center()
                .y)
            .abs()
            < 3.
    );
    d.click_at(first);
    assert_eq!(d.app.state.animation_selected_key, Some((0, 0)));
    d.drag(first.lerp(last, 0.6), first.lerp(last, 0.9));
    assert!(d.app.bridge.pop_native_command().is_none());
    d.click_at(first);
    d.drag(last, first.lerp(last, 0.5));
    let NativeGuiCommand::AnimationClipSetCurve { patch, .. } = d.command() else {
        panic!()
    };
    let keys = &patch["keys"];
    assert_eq!(keys[0]["time"], 0.);
    assert_eq!(keys[0]["inTangent"], 1.5);
    assert_eq!(keys[0]["outWeight"], 0.5);
    assert!(keys[0].get("inWeight").is_none());
    assert!((keys[1]["time"].as_f64().unwrap() - 0.5).abs() < 0.005);
    assert_eq!(keys[1]["outTangent"], -1.);
    assert_eq!(keys[1]["inWeight"], 0.25);
    assert!(keys[1].get("outWeight").is_none());
    assert!(d.app.bridge.pop_native_command().is_none());
    let mut d = keyed_clip();
    d.stable();
    let at = first.lerp(last, 0.25);
    d.click_at(at);
    d.click_at(at);
    assert!(
        matches!(d.command(),NativeGuiCommand::AnimationClipSetCurve{patch,..} if patch["keys"].as_array().unwrap().len()==3)
    );
}

#[test]
fn numeric_drag_commits_once_and_a_stale_clip_cannot_replace_the_active_binding() {
    let mut d = keyed_clip();
    d.app
        .apply_native_response(NativeGuiResponse::AnimationClip {
            path: "Assets/Other.anim".into(),
            data: json!({}),
        });
    d.click("Curves");
    let out = d.stable();
    let time = label_rect(&out, "Time (s)");
    let value = label_rect(&out, "Value");
    let first = out
        .shapes
        .iter()
        .find_map(|s| match &s.shape {
            egui::Shape::Text(t)
                if t.pos.y > time.bottom()
                    && t.pos.x >= time.left() - 1.
                    && t.pos.x < value.left()
                    && t.galley.text().starts_with('0') =>
            {
                Some(t.pos + t.galley.size() * 0.5)
            }
            _ => None,
        })
        .expect("time field");
    d.drag(first, first + vec2(90., 0.));
    let NativeGuiCommand::AnimationClipSetCurve { patch, .. } = d.command() else {
        panic!()
    };
    assert_eq!(patch["keys"][0]["value"], 4.);
    assert_eq!(patch["keys"][1]["value"], 2.);
    assert_eq!(patch["keys"][1]["outWeight"], 0.5);
    assert!(d.app.bridge.pop_native_command().is_none());
}

#[test]
fn profiler_reuses_plots_on_scrub_and_invalidates_on_legend_or_sample_change() {
    let mut d = Dock::core(show_profiler);
    let area = |out: &egui::FullOutput| {
        out.shapes
            .iter()
            .find_map(|s| match &s.shape {
                egui::Shape::Mesh(m) if m.vertices.len() == 24 => Some(std::sync::Arc::clone(m)),
                _ => None,
            })
            .unwrap()
    };
    let out = d.stable();
    let first = area(&out);
    d.click_at(first.calc_bounds().center());
    assert!(std::sync::Arc::ptr_eq(&first, &area(&d.stable())));
    let legend = out
        .shapes
        .iter()
        .find_map(|s| match &s.shape {
            egui::Shape::Text(t) if t.galley.text() == "Rendering" => Some(t.pos + vec2(2., 5.)),
            _ => None,
        })
        .unwrap();
    d.click_at(legend);
    assert!(!std::sync::Arc::ptr_eq(&first, &area(&d.stable())));
    d.click("Current");
    d.app
        .apply_native_response(NativeGuiResponse::RuntimeStats {
            stats: Default::default(),
        });
    let out = d.stable();
    assert!(
        collect_shape_texts(&out)
            .iter()
            .any(|s| s.contains("CPU phases were not recorded"))
    );
    let header = out
        .shapes
        .iter()
        .find_map(|s| match &s.shape {
            egui::Shape::Text(t)
                if t.galley.text() == "Rendering" && t.pos.y > legend.y + 80. && t.pos.y < 400. =>
            {
                Some(t.pos + vec2(2., 5.))
            }
            _ => None,
        })
        .unwrap();
    d.click_at(header);
    assert!(
        collect_shape_texts(&d.stable())
            .iter()
            .any(|s| s.contains("Render Passes") && s.contains("Shadow Passes"))
    );
}

#[test]
fn sorting_layers_add_reorder_remove_and_disable_boundary_moves() {
    let mut d = Dock::new(crate::panels::project_settings::show, 1344., 1);
    d.height = 1800.;
    d.app.state.settings_active_section = crate::state::ProjectSettingsSection::TagsAndLayers;
    d.app.state.tags_layers_raw = json!({"sortingLayers":[{"name":"Default","builtin":true},{"name":"Trees"},{"name":"Leaves"}]});
    d.app.ctx.data_mut(|data| {
        data.insert_temp(
            egui::Id::NULL.with("ps_new_sorting_layer"),
            "  Rocks  ".to_string(),
        )
    });
    d.click("Dn");
    assert!(d.app.bridge.pop_native_command().is_none());
    for (label, patch) in [
        ("Up", json!({"reorder":["Default","Leaves","Trees"]})),
        ("×", json!({"remove":["Leaves"]})),
        ("+ Add", json!({"add":["Rocks"]})),
    ] {
        d.click(label);
        assert_eq!(
            d.command(),
            NativeGuiCommand::TagsLayersSet {
                patch: json!({"sortingLayers":patch})
            }
        );
    }
}

#[test]
fn navigation_user_area_commits_name_and_cost_once_by_native_index() {
    let mut d = Dock::core(show_navigation);
    d.click("Areas");
    let out = d.stable();
    d.click("Mud");
    d.key(egui::Key::Enter);
    assert!(d.app.bridge.pop_native_command().is_none());
    let y = label_rect(&out, "Mud").center().y;
    let cost = pos2(label_rect(&out, "Cost").left() + 10., y);
    d.drag(cost, cost + vec2(20., 0.));
    assert!(
        matches!(d.command(),NativeGuiCommand::NavMeshSetArea{index:3,cost,name} if cost>4. && name=="Mud")
    );
    d.click("Mud");
    d.draw(vec![egui::Event::Text("s".into())]);
    d.key(egui::Key::Enter);
    assert!(
        matches!(d.command(),NativeGuiCommand::NavMeshSetArea{index:3,name,..} if name.contains('s'))
    );
    assert!(d.app.bridge.pop_native_command().is_none());
}

#[test]
fn animator_parameter_default_confirmation_and_play_mode_guard() {
    let mut d = Dock::new(show_parameters, 768., 1);
    d.app.state.animator_controller_path = "Assets/Move.controller".into();
    d.app.state.animator_controller_raw = json!({"path":"Assets/Move.controller",
        "parameters":[{"name":"Grounded","type":"Bool","defaultBool":false}]});
    let out = d.stable();
    let check = label_rect(&out, "Bool").left_center() + vec2(232., 0.);
    d.click_at(check);
    let NativeGuiCommand::AnimatorControllerEdit { path, patch } = d.command() else {
        panic!()
    };
    assert_eq!(path, "Assets/Move.controller");
    assert_eq!(
        patch,
        json!({"op":"add_parameter","name":"Grounded","type":"Bool","defaultBool":true,"layer":0,"path":path})
    );
    let remove = label_rect(&out, "Grounded").left_center() - vec2(16., 0.);
    d.click_at(remove);
    assert!(d.app.bridge.pop_native_command().is_none());
    d.click("Remove");
    assert!(
        matches!(d.command(),NativeGuiCommand::AnimatorControllerEdit{patch,..} if patch["op"]=="remove_parameter" && patch["name"]=="Grounded")
    );
    d.app.state.status.is_playing = true;
    let out = d.stable();
    label_rect(&out, "Read-only in Play mode");
    d.click_at(label_rect(&out, "Bool").left_center() + vec2(232., 0.));
    assert!(d.app.bridge.pop_native_command().is_none());
}

#[test]
fn shortcut_profile_lifecycle_and_cancel_or_keep_conflicts() {
    use crate::panels::preferences::PendingRebindCapture;
    use crate::shortcuts::{ShortcutChord, ShortcutKey};
    let mut d = Dock::new(shortcuts, 1344., 1);
    for (menu, expected) in [
        ("Create new profile...", "My Profile"),
        ("Duplicate active profile...", "My Profile Copy"),
        ("Rename active profile...", "Tools"),
    ] {
        d.click("Profile Actions");
        d.click(menu);
        d.app.state.shortcuts_ui.profile_modal.as_mut().unwrap().1 = expected.into();
        d.click("Confirm");
        assert_eq!(d.app.state.shortcuts_store.active_profile, expected);
    }
    for (action, conflict) in [("Cancel", false), ("Create Conflict", true)] {
        d.app.state.shortcuts_ui.capturing = Some(PendingRebindCapture {
            command_id: "Tools/Rotate".into(),
            display_name: "Rotate".into(),
            default_chord: Some(ShortcutChord::key(ShortcutKey::E)),
        });
        d.key(egui::Key::W);
        assert!(d.app.state.shortcuts_ui.pending_conflict.is_some());
        d.click(action);
        assert!(d.app.state.shortcuts_ui.pending_conflict.is_none());
        assert_eq!(
            d.app.state.shortcuts_compiled.conflict_count() > 0,
            conflict
        );
    }
    d.click("Profile Actions");
    d.click("Reset profile to defaults");
    assert_eq!(d.app.state.shortcuts_compiled.conflict_count(), 0);
    d.click("Profile Actions");
    d.click("Delete active profile");
    assert!(
        !d.app
            .state
            .shortcuts_store
            .profile_names()
            .iter()
            .any(|s| s == "Tools")
    );
}

#[test]
fn light_explorer_edits_target_the_component_and_mixer_faders_use_db() {
    let mut d = Dock::core(show_light_explorer);
    let out = d.stable();
    let on = pos2(
        label_rect(&out, "On").center().x,
        label_rect(&out, "Directional Light").center().y,
    );
    d.click_at(on);
    assert_eq!(
        d.command(),
        NativeGuiCommand::ComponentSetEnabled {
            id: "Light".into(),
            enabled: false
        }
    );
    for (initial, chosen, prop, value) in [
        ("Directional", "Point", "m_Type", 2),
        ("Mixed", "Realtime", "m_Lightmapping", 4),
        ("Soft", "Hard", "m_Shadows.m_Type", 1),
    ] {
        d.click(initial);
        d.click(chosen);
        assert!(
            matches!(d.command(),NativeGuiCommand::PropertySet{target_id,property_path,value:v,..}
            if target_id=="Light" && property_path==prop && v==value)
        );
    }
    let mut d = Dock::core(show_audio_mixer);
    let out = d.stable();
    let tracks = out
        .shapes
        .iter()
        .filter_map(|s| match &s.shape {
            egui::Shape::Rect(r) if r.rect.size() == vec2(8., 176.) => Some(r.rect.center()),
            _ => None,
        })
        .collect::<Vec<_>>();
    assert_eq!(tracks.len(), 2);
    d.click_at(tracks[0]);
    assert!(
        matches!(d.command(),NativeGuiCommand::AudioMixerMasterSet{volume_db:Some(v),..} if (v+37.).abs()<0.1)
    );
    d.click_at(tracks[1]);
    assert!(
        matches!(d.command(),NativeGuiCommand::AudioMixerGroupSet{volume_db:Some(v),group_path,..} if (v+37.).abs()<0.1 && group_path=="Master/SFX")
    );
}

#[test]
fn clip_creation_and_property_add_use_distinct_paths_and_bindings() {
    let mut empty = Dock::new(show_animation, 1344., 1);
    empty.app.state.assets.clear();
    empty.click("+ Create Sample AnimationClip");
    assert!(
        matches!(empty.command(),NativeGuiCommand::AnimationClipSetCurve{path,patch} if path=="Assets/NewAnimation.anim" && patch["createIfMissing"]==true && patch["keys"].as_array().unwrap().len()==3)
    );
    let mut d = keyed_clip();
    d.click("+ Add");
    assert!(
        matches!(d.command(),NativeGuiCommand::AnimationClipSetCurve{path,patch} if path=="Assets/Move.anim" && patch["propertyName"]=="m_LocalPosition.y" && patch["relativePath"]=="" && patch.get("createIfMissing").is_none())
    );
}

fn menu_bar(ui: &mut egui::Ui, state: &mut EditorState, bridge: &EditorBridge) {
    crate::panels::chrome::show_menu_bar(ui, state, &mut Default::default(), bridge);
}

#[test]
fn menu_scene_clipboard_history_script_and_transport_commands() {
    let mut d = Dock::new(menu_bar, 1344., 1);
    for (item, setup) in [
        ("New Scene", "DefaultGameObjects"),
        ("New Empty Scene", "EmptyScene"),
    ] {
        d.click("File");
        d.click(item);
        assert_eq!(
            d.command(),
            NativeGuiCommand::SceneNew {
                setup: setup.into(),
                mode: "Single".into()
            }
        );
    }
    for (name, action) in [("Cut", 1), ("Copy", 0), ("Duplicate", 4), ("Paste", 2)] {
        d.click("Edit");
        d.click(name);
        assert_eq!(
            d.command(),
            NativeGuiCommand::GameObjectCopyPaste {
                action,
                ids: if name == "Paste" {
                    vec![]
                } else {
                    vec!["Player".into()]
                },
                target_parent_id: (name == "Paste").then(|| "Player".into()),
                target_scene: None,
            }
        );
    }
    d.app.state.status.is_playing = true;
    for (menu, label, expected) in [
        (
            "Edit",
            "Delete",
            NativeGuiCommand::GameObjectDelete {
                id: "Player".into(),
            },
        ),
        ("Edit", "Undo", NativeGuiCommand::Undo { steps: 1 }),
        ("Edit", "Redo", NativeGuiCommand::Redo { steps: 1 }),
        ("Edit", "Step", NativeGuiCommand::PlayStep { frames: 1 }),
        ("Assets", "Refresh", NativeGuiCommand::AssetRefresh),
        (
            "Assets",
            "Recompile Scripts",
            NativeGuiCommand::ScriptsCompile {
                reload: true,
                force: false,
            },
        ),
    ] {
        d.click(menu);
        d.click(label);
        assert_eq!(d.command(), expected);
    }
    let mut toolbar = Dock::new(
        |ui, s, b| crate::panels::chrome::show_toolbar(ui, s, &mut Default::default(), b),
        1344.,
        1,
    );
    toolbar.click("Global");
    assert_eq!(
        toolbar.command(),
        NativeGuiCommand::EditorToolSet {
            tool: None,
            pivot_space: Some(toolbar.app.state.pivot_space.as_mcp_str().into())
        }
    );
}

#[test]
fn creation_menus_scope_assets_and_ui_objects_to_current_selection() {
    for (label, kind, file) in [
        ("Folder", "folder", "New Folder"),
        ("Material", "material", "New Material.mat"),
        ("Scene", "text", "New Scene.unity"),
        ("C# Script", "script", "NewBehaviourScript.cs"),
    ] {
        let mut d = Dock::new(menu_bar, 1344., 1);
        d.app.state.project_current_folder = "Assets/Content".into();
        d.click("Assets");
        d.click("Create");
        d.click(label);
        let NativeGuiCommand::AssetCreate {
            kind: actual,
            path,
            contents,
            ..
        } = d.command()
        else {
            panic!()
        };
        assert_eq!(actual, kind);
        assert_eq!(path, format!("Assets/Content/{file}"));
        assert_eq!(contents.is_some(), kind == "text");
    }
    for label in ["Button", "Image", "Text", "Canvas"] {
        let mut d = Dock::new(menu_bar, 1344., 1);
        d.click("GameObject");
        d.click("UI");
        d.click(label);
        assert_eq!(
            d.command(),
            NativeGuiCommand::UiCreate {
                kind: label.to_lowercase(),
                parent_id: Some("Player".into()),
                scene: None
            }
        );
    }
}

#[test]
fn async_compilation_respects_environment_and_sends_only_changed_settings() {
    use unbound_app::render::async_shader_config as cfg;
    let mut d = Dock::new(crate::panels::project_settings::show, 1344., 1);
    d.app.state.settings_active_section = crate::state::ProjectSettingsSection::Editor;
    let before = cfg::user_enabled();
    d.click("Asynchronous Shader Compilation");
    let current = cfg::user_enabled();
    cfg::set_user_enabled(before);
    if cfg::env_override().is_some() {
        assert_eq!(current, before);
        assert!(d.app.bridge.pop_native_command().is_none());
    } else {
        assert_ne!(current, before);
        assert_eq!(
            d.command(),
            NativeGuiCommand::SetAsyncShaderCompilation { enabled: current }
        );
    }
}

#[test]
fn animator_motion_layer_and_removals_use_the_selected_graph() {
    let mut d = Dock::new(show_animator, 1344., 1);
    d.app.state.animator_controller_path = "Assets/Move.controller".into();
    d.app.state.animator_controller_raw = json!({
        "path":"Assets/Move.controller","layers":[
          {"name":"Main","defaultState":"Idle","states":[
            {"name":"Idle","position":[0,0,0],"transitions":[{"to":"Walk"}]},
            {"name":"Walk","position":[230,0,0]}]},
          {"name":"Overlay","states":[]}],"parameters":[]
    });
    let check = |d: &Dock, op: &str| {
        let NativeGuiCommand::AnimatorControllerEdit { path, patch } = d.command() else {
            panic!()
        };
        assert_eq!(path, "Assets/Move.controller");
        assert_eq!(patch["layer"], 0);
        assert_eq!(patch["op"], op);
        patch
    };
    d.click("+ Layer");
    d.click("Name");
    d.draw(vec![egui::Event::Text("Gesture".into())]);
    d.click("Create");
    assert_eq!(check(&d, "add_layer")["name"], "Gesture");
    d.click("Idle");
    d.click("None");
    d.click("Walk.anim");
    assert_eq!(
        check(&d, "edit_state")["motionPath"],
        "Assets/Gameplay/Walk.anim"
    );
    let out = d.stable();
    let transition = out
        .shapes
        .iter()
        .find_map(|s| match &s.shape {
            egui::Shape::Text(t) if t.galley.text() == "Walk" && t.pos.x > d.width - 296. => {
                Some(t.pos + vec2(-16., t.galley.size().y * 0.5))
            }
            _ => None,
        })
        .unwrap();
    for (where_, op) in [
        (transition, "remove_transition"),
        (
            label_rect(&out, "Default State").right_center() + vec2(16., 0.),
            "remove_state",
        ),
        (
            label_rect(&out, "+ State").right_center() + vec2(22., 0.),
            "remove_layer",
        ),
    ] {
        d.click_at(where_);
        assert!(d.app.bridge.pop_native_command().is_none());
        d.click("Remove");
        let patch = check(&d, op);
        if op == "remove_transition" {
            assert_eq!(patch["from"], "Idle");
            assert_eq!(patch["index"], 0);
        } else if op == "remove_state" {
            assert_eq!(patch["name"], "Idle");
        }
    }
}

#[test]
fn curve_table_add_and_remove_use_the_selected_binding() {
    let mut d = keyed_clip();
    d.click("Curves");
    for (button, count) in [("+ Add Key", 3), ("x", 1)] {
        d.click(button);
        let NativeGuiCommand::AnimationClipSetCurve { patch, .. } = d.command() else {
            panic!()
        };
        assert_eq!(patch["relativePath"], "Root");
        assert_eq!(patch["propertyName"], "m_LocalPosition.x");
        assert_eq!(patch["keys"].as_array().unwrap().len(), count);
        assert_eq!(patch["keys"][0]["outWeight"], 0.5);
    }
}

#[test]
fn profiler_detail_tabs_preserve_frame_and_explain_missing_markers() {
    let mut d = Dock::core(show_profiler);
    d.app.state.profiler_selected_idx = Some(3);
    d.click("Hierarchy");
    label_rect(&d.stable(), "Time ms");
    d.click("Raw Hierarchy");
    label_rect(&d.stable(), "Raw markers unavailable in local capture");
    d.click("Show Hierarchy");
    label_rect(&d.stable(), "Time ms");
    d.click("Timeline");
    label_rect(&d.stable(), "CPU Frame Breakdown");
    assert_eq!(d.app.state.profiler_selected_idx, Some(3));
}

#[test]
fn package_sort_keeps_the_selected_detail() {
    let mut d = Dock::new(
        crate::panels::build_packages_validator::show_package_manager,
        1060.,
        1,
    );
    d.app
        .apply_native_response(NativeGuiResponse::PackagesList {
            data: json!({"packages":[
                {"name":"alpha","description":"Selected dependency"},
                {"name":"zebra","description":"Second dependency"}
            ]}),
        });
    let top = |out: &egui::FullOutput| {
        out.shapes
            .iter()
            .find_map(|s| match &s.shape {
                egui::Shape::Text(t)
                    if t.galley.text() == "Alpha" || t.galley.text() == "Zebra" =>
                {
                    Some(t.galley.text().to_owned())
                }
                _ => None,
            })
            .unwrap()
    };
    assert_eq!(top(&d.stable()), "Alpha");
    d.click("Name");
    let out = d.stable();
    assert_eq!(top(&out), "Zebra");
    label_rect(&out, "Selected dependency");
    d.click("Zebra");
    let out = d.stable();
    label_rect(&out, "Second dependency");
    let pos = label_rect(&out, "Copy package ID").center();
    for pressed in [true, false] {
        let out = d.draw(vec![
            egui::Event::PointerMoved(pos),
            egui::Event::PointerButton {
                pos,
                button: egui::PointerButton::Primary,
                pressed,
                modifiers: Default::default(),
            },
        ]);
        if !pressed {
            assert!(out.platform_output.commands.iter().any(
                |command| matches!(command,egui::OutputCommand::CopyText(text) if text=="zebra")
            ));
        }
    }
}

#[test]
fn bake_actions_stay_reachable_in_a_short_dock() {
    for (panel, name) in [
        (show_lighting as Panel, "Generate Lighting"),
        (show_navigation, "Bake"),
        (show_occlusion_culling, "Bake"),
    ] {
        let mut d = Dock::core(panel);
        d.app.state.lighting_state.active_tab = 0;
        d.app.state.occlusion_state.active_tab = 1;
        d.height = 320.;
        d.width = 400.;
        let button = label_rect(&d.stable(), name);
        assert!(
            button.bottom() <= d.height && button.center().y > d.height - 46.,
            "{name}: {button:?}"
        );
    }
}

#[test]
fn staged_importer_footer_leaves_room_for_preview_in_the_inspector() {
    use unbound_runtime::editor_gui_ubi1::{NativeImporterData, NativeImporterPayload};
    for width in [288., 460.] {
        let mut d = Dock::new(crate::panels::inspector::show, width, 1);
        d.height = 640.;
        let s = &mut d.app.state;
        let path = "Assets/Map.png";
        s.selected_ids.clear();
        s.active_selection_id = None;
        s.selected_asset_path = Some(path.into());
        s.inspected_asset_path = Some(path.into());
        let data = NativeImporterData {
            asset_path: path.into(),
            importer_type: "Texture".into(),
            payload: NativeImporterPayload::Texture(Default::default()),
            ..Default::default()
        };
        s.inspected_importer_clean = Some(data.clone());
        s.inspected_importer_draft = Some(data);
        s.asset_preview.expanded = true;
        s.asset_preview.height = 220.;
        s.asset_preview.asset_path = path.into();
        let out = d.stable();
        let apply = label_rect(&out, "Apply");
        let channels = label_rect(&out, "RGBA");
        let canvas = label_rect(&out, "Rendering GPU preview...");
        assert!(
            apply.bottom() < channels.top()
                && channels.bottom() < canvas.top()
                && canvas.bottom() < d.height
        );
        assert!(apply.right() <= width && label_rect(&out, "Revert").right() < apply.left());
    }
}

#[test]
fn animation_views_track_the_same_ruler_position() {
    let mut d = keyed_clip();
    d.app.state.animation_playhead = 0.375;
    let mut anchor = None;
    for curves in [false, true] {
        d.app.state.animation_mode_curves = curves;
        let out = d.stable();
        let mut count = 0;
        for s in &out.shapes {
            if let egui::Shape::LineSegment { points, stroke } = &s.shape
                && stroke.color == d.app.state.theme.sem_prefab
                && stroke.width == 1.5
                && points[0].x == points[1].x
                && (points[0].y - points[1].y).abs() >= 20.
            {
                let x = points[0].x;
                assert!((*anchor.get_or_insert(x) - x).abs() < 0.5);
                count += 1;
            }
        }
        assert_eq!(count, 2, "ruler and chart in curves mode {curves}");
    }
}

#[test]
fn mixer_source_actions_scroll_into_view_between_both_rails() {
    let mut d = Dock::core(show_audio_mixer);
    d.width = 930.;
    let source = &mut d.app.state.audio_mixer_state.sources[0];
    source.go_name = "Ambient sound for the entrance hall".into();
    source.clip_name = "Outdoor ambience with footsteps and birds".into();
    source.mixer_group = "Master/Environment/Outdoor/Ambience".into();
    let id = source.go_id.clone();
    let pos = label_rect(&d.stable(), "GameObject").center();
    d.draw(vec![egui::Event::PointerMoved(pos)]);
    d.draw(vec![egui::Event::MouseWheel {
        unit: egui::MouseWheelUnit::Point,
        delta: vec2(-3000., 0.),
        phase: egui::TouchPhase::Move,
        source: egui::MouseWheelSource::Unknown,
        modifiers: Default::default(),
    }]);
    let out = d.stable();
    let focus = label_rect(&out, "Focus");
    assert!(focus.right() <= d.width - 252.);
    d.click_at(focus.center());
    assert!(
        matches!(d.command(),NativeGuiCommand::EditorCameraFocus{target_id:Some(target)} if target==id)
    );
}

#[test]
fn scene_grid_overlay_toggles_from_the_chevron_and_label() {
    let mut d = Dock::new(
        |ui, s, b| {
            crate::panels::gizmo_overlay::paint_scene_overlays(
                ui,
                ui.available_rect_before_wrap(),
                s,
                b,
            )
        },
        460.,
        1,
    );
    d.height = 320.;
    d.app.state.scene_overlays.visible = true;
    d.app.state.scene_overlays.grid_open = true;
    d.app.state.scene_overlays.grid_collapsed = true;
    let grid = label_rect(&d.stable(), "Grid");
    d.click_at(grid.left_center() - vec2(9., 0.));
    assert!(!d.app.state.scene_overlays.grid_collapsed);
    d.click("Grid");
    assert!(d.app.state.scene_overlays.grid_collapsed);
    assert!(d.app.bridge.pop_native_command().is_none());
}
