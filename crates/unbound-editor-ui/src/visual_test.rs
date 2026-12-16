//! Render the actual editor without a project, window server, or managed domain.
//! Set UNBOUND_UI_CAPTURE to a PNG path in the run cache to also exercise the GPU pass.
//! UNBOUND_UI_SCENE supplies an optional viewport PNG. UI assets always come from the editor.
use super::*;
use crate::layout::LayoutPreset;
use crate::state::{ComponentSummary, GameObjectNode, SceneTree, TransformData};
use egui::{ColorImage, RawInput, Rect, TextureOptions, pos2, vec2};
use serde_json::json;

fn node(name: &str, children: Vec<GameObjectNode>) -> GameObjectNode {
    GameObjectNode {
        name: name.into(),
        id: name.into(),
        children,
        active_self: true,
        active_in_hierarchy: true,
        tag: "Untagged".into(),
        ..Default::default()
    }
}

fn component(name: &str) -> ComponentSummary {
    ComponentSummary {
        id: name.into(),
        short_name: name.into(),
        type_name: format!("UnityEngine.{name}"),
        ..Default::default()
    }
}

fn fixture() -> EditorApp {
    let mut app = EditorApp::new(
        EditorBridge::new(Arc::default()),
        ThemePreset::Noir,
        Arc::default(),
    );
    app.layout.apply_preset(LayoutPreset::Default);
    let s = &mut app.state;
    s.theme = crate::Theme::from_preset(ThemePreset::Noir);
    s.preferences = crate::panels::preferences::EditorPreferences::default();
    s.preferences.clone().apply_to_state(s);
    s.shortcuts_store = crate::shortcuts::ShortcutProfileStore::default();
    s.recompile_shortcuts();
    s.status.phase = unbound_mcp::SessionPhase::Edit;
    s.pivot_mode = PivotMode::Center;
    s.pivot_space = PivotSpace::Global;
    s.console_counts.logs = 1;
    let leaf = |name: &str| node(name, vec![]);
    let group = |name: &str| node(name, vec![leaf("Child")]);
    let object = |name: &str, ty: &str| GameObjectNode {
        components: vec![component(ty)],
        ..leaf(name)
    };
    let mut player = node("Player", vec![group("Armature"), leaf("Player Mesh")]);
    player.tag = "Player".into();
    player.components = [
        "Transform",
        "Animator",
        "CapsuleCollider",
        "PlayerMovement",
        "Rigidbody",
        "AudioSource",
    ]
    .map(component)
    .into();
    s.scenes = vec![SceneTree {
        name: "DemoScene".into(),
        is_active: true,
        is_loaded: true,
        roots: vec![
            object("Main Camera", "Camera"),
            node(
                "Lighting",
                vec![
                    object("Directional Light", "Light"),
                    object("Point Light", "Light"),
                ],
            ),
            node(
                "Level A",
                vec![group("Room Start"), group("Room Finish"), group("Hallway")],
            ),
            player,
            object("Follow Camera", "Camera"),
            leaf("GameEnding"),
            group("FaderCanvas"),
            leaf("EventSystem"),
            group("Enemies"),
            group("Waypoints"),
            object("Audio", "AudioSource"),
            group("Key&Door"),
        ],
        ..Default::default()
    }];
    s.hierarchy_expanded = ["Lighting", "Level A", "Player"].map(String::from).into();
    s.active_selection_id = Some("Player".into());
    s.selected_ids = vec!["Player".into()];
    s.inspected_transform = Some(TransformData {
        go_id: "Player".into(),
        local_position: [1.24, 0., -4.25],
        local_euler_angles: [0., 135., 0.],
        local_scale: [1.; 3],
        ..Default::default()
    });
    s.inspector_collapsed_comps = ["Rigidbody", "AudioSource"].map(String::from).into();
    let field = |name: &str, kind: &str, value: Value| SerializedProp {
        name: name.into(),
        property_path: name.into(),
        property_type: kind.into(),
        value,
        ..Default::default()
    };
    let asset =
        |name: &str, reference: &str| field(name, "ObjectReference", json!({"name":reference}));
    s.inspected_component_props.insert(
        "Animator".into(),
        vec![
            asset("m_Controller", "Player"),
            asset("m_Avatar", "PlayerAvatar"),
            field("m_ApplyRootMotion", "Boolean", json!(true)),
        ],
    );
    s.inspected_component_props.insert(
        "CapsuleCollider".into(),
        vec![
            field("m_IsTrigger", "Boolean", json!(false)),
            field("m_Radius", "Float", json!(0.45)),
            field("m_Height", "Float", json!(1.86)),
            field("m_Direction", "Integer", json!(1)),
        ],
    );
    s.inspected_component_props.insert(
        "PlayerMovement".into(),
        vec![
            field("speed", "Float", json!(4.5)),
            field("turnSpeed", "Float", json!(12)),
            asset("footsteps", "Wood_Footstep"),
        ],
    );
    s.project_current_folder = "Assets/Gameplay".into();
    s.assets = parse_assets(&json!({"assets":[
        {"path":"Assets/Gameplay","isFolder":true},{"path":"Assets/Materials","isFolder":true},
        {"path":"Assets/Scenes","isFolder":true},{"path":"Packages","isFolder":true},
        {"path":"Assets/Gameplay/Audio","isFolder":true},{"path":"Assets/Gameplay/Prefabs","isFolder":true},
        {"path":"Assets/Gameplay/Player.prefab","type":"GameObject"},
        {"path":"Assets/Gameplay/Movement.cs","type":"MonoScript"},
        {"path":"Assets/Gameplay/Wood.mat","type":"Material"},
        {"path":"Assets/Gameplay/Floor.png","type":"Texture2D"},
        {"path":"Assets/Gameplay/Walk.anim","type":"AnimationClip"},
        {"path":"Assets/Gameplay/Main.unity","type":"SceneAsset"}
    ]}));
    s.project_folder_children = build_project_folder_children(&s.assets);
    app
}

fn input(scale: u32) -> RawInput {
    let mut input = RawInput {
        screen_rect: Some(Rect::from_min_size(pos2(0., 0.), vec2(1344., 840.))),
        time: Some(1.),
        ..Default::default()
    };
    input
        .viewports
        .get_mut(&egui::ViewportId::ROOT)
        .unwrap()
        .native_pixels_per_point = Some(scale as f32);
    input
}

fn frame(app: &mut EditorApp, scale: u32) -> egui::FullOutput {
    app.ui_frame(input(scale))
}

#[test]
fn workspace_controls_route_clicks_at_both_densities() {
    for scale in [1, 2] {
        let mut app = fixture();
        let mut output = frame(&mut app, scale);
        output.append(frame(&mut app, scale));
        output.textures_delta.clear();
        let label = |name: &str| {
            output
                .shapes
                .iter()
                .find_map(|shape| match &shape.shape {
                    egui::Shape::Text(t) if t.galley.text() == name && t.pos.y > 100. => {
                        Some(Rect::from_min_size(t.pos, t.galley.size()))
                    }
                    _ => None,
                })
                .unwrap_or_else(|| panic!("missing {name}"))
        };
        let click = |app: &mut EditorApp, pos| {
            for pressed in [true, false] {
                let mut raw = input(scale);
                raw.events.push(egui::Event::PointerMoved(pos));
                raw.events.push(egui::Event::PointerButton {
                    pos,
                    pressed,
                    button: egui::PointerButton::Primary,
                    modifiers: egui::Modifiers::NONE,
                });
                app.ui_frame(raw).textures_delta.clear();
            }
        };
        let field = pos2(label("0.45").left(), label("Is Trigger").center().y);
        let bridge = app.bridge.clone();
        let mutation = || bridge.pop_native_command();
        click(&mut app, field + vec2(80., 0.));
        assert!(mutation().is_none());
        click(&mut app, field);
        let queued = mutation().expect("checkbox click");
        assert_eq!(
            queued.command,
            NativeGuiCommand::PropertySet {
                target_id: "CapsuleCollider".into(),
                property_path: "m_IsTrigger".into(),
                value: json!(true),
                undo_group_name: None,
            }
        );
        click(&mut app, label("Assets").center());
        assert_eq!(app.state.project_current_folder, "Assets");
    }
}

#[test]
fn default_workspace() {
    let mut app = fixture();
    let scale = std::env::var("UNBOUND_UI_SCALE").map_or(2, |s| s.parse::<u32>().unwrap());
    assert!((1..=3).contains(&scale));
    let scene = std::env::var_os("UNBOUND_UI_SCENE").map(|file| {
        let pixels = image::open(file).unwrap().into_rgba8();
        let image = ColorImage::from_rgba_unmultiplied(
            [pixels.width() as usize, pixels.height() as usize],
            pixels.as_raw(),
        );
        app.ctx.load_texture("scene", image, TextureOptions::LINEAR)
    });
    app.state.scene_viewport_texture_id = scene.as_ref().map(|texture| texture.id());
    let mut output = frame(&mut app, scale);
    for _ in 0..2 {
        output.append(frame(&mut app, scale));
    }
    let labels: Vec<_> = output
        .shapes
        .iter()
        .filter_map(|s| match &s.shape {
            egui::Shape::Text(t) => Some((
                t.galley.text(),
                t.pos.x,
                t.pos.y,
                t.galley.size().x,
                t.galley.size().y,
            )),
            _ => None,
        })
        .collect();
    let vp = app.state.scene_viewport_rect.unwrap();
    assert!(
        (vp.left() - 250.).abs() < 3. && (vp.bottom() - 599.).abs() < 6.,
        "{vp:?}"
    );
    for label in [
        "Hierarchy",
        "Scene",
        "Inspector",
        "Transform",
        "Project",
        "Search Project",
        "Gameplay",
        "PlayerAvatar",
        "Turn Speed",
        "Y-Axis",
    ] {
        assert!(labels.iter().any(|l| l.0 == label), "missing {label}");
    }
    let mut tile_row = None;
    for name in [
        "Audio", "Prefabs", "Floor", "Main", "Movement", "Player", "Walk", "Wood",
    ] {
        let tile = labels
            .iter()
            .find(|l| l.0 == name && l.1 > vp.left() && l.1 < vp.right() && l.2 > vp.bottom())
            .unwrap_or_else(|| panic!("missing tile {name}"));
        assert_eq!(*tile_row.get_or_insert(tile.2), tile.2, "wrapped {name}");
    }
    if let Some(path) = std::env::var_os("UNBOUND_UI_CAPTURE").map(std::path::PathBuf::from) {
        std::fs::write(
            path.with_extension("json"),
            serde_json::to_vec(
                &json!({"viewport":[vp.left(),vp.top(),vp.right(),vp.bottom()],"labels":labels}),
            )
            .unwrap(),
        )
        .unwrap();
        capture(&mut app, output, 1344 * scale, 840 * scale, &path);
    } else {
        output.textures_delta.clear();
    }
}

fn capture(
    app: &mut EditorApp,
    output: egui::FullOutput,
    width: u32,
    height: u32,
    path: &std::path::Path,
) {
    // Native wgpu adapters and devices are returned synchronously.
    fn ready<T>(future: impl std::future::Future<Output = T>) -> T {
        use std::task::{Context, Poll, Waker};
        match std::pin::pin!(future).poll(&mut Context::from_waker(Waker::noop())) {
            Poll::Ready(value) => value,
            Poll::Pending => panic!("expected a native GPU backend"),
        }
    }
    let instance = wgpu::Instance::new(wgpu::InstanceDescriptor::new_without_display_handle());
    let adapter = ready(instance.request_adapter(&Default::default())).unwrap();
    let (device, queue) = ready(adapter.request_device(&Default::default())).unwrap();
    let format = wgpu::TextureFormat::Rgba8Unorm;
    let size = wgpu::Extent3d {
        width,
        height,
        depth_or_array_layers: 1,
    };
    let texture = device.create_texture(&wgpu::TextureDescriptor {
        label: None,
        size,
        mip_level_count: 1,
        sample_count: 1,
        dimension: wgpu::TextureDimension::D2,
        format,
        usage: wgpu::TextureUsages::RENDER_ATTACHMENT | wgpu::TextureUsages::COPY_SRC,
        view_formats: &[],
    });
    let view = texture.create_view(&Default::default());
    app.renderer = Some(EditorApp::renderer(&device, format));
    app.paint_frame(
        &device,
        &queue,
        device.create_command_encoder(&Default::default()),
        &view,
        (width, height),
        output,
        None,
    );
    let row = width * 4;
    let stride = row.next_multiple_of(wgpu::COPY_BYTES_PER_ROW_ALIGNMENT);
    let buffer = device.create_buffer(&wgpu::BufferDescriptor {
        label: None,
        size: u64::from(stride) * u64::from(height),
        usage: wgpu::BufferUsages::COPY_DST | wgpu::BufferUsages::MAP_READ,
        mapped_at_creation: false,
    });
    let mut encoder = device.create_command_encoder(&Default::default());
    encoder.copy_texture_to_buffer(
        texture.as_image_copy(),
        wgpu::TexelCopyBufferInfo {
            buffer: &buffer,
            layout: wgpu::TexelCopyBufferLayout {
                offset: 0,
                bytes_per_row: Some(stride),
                rows_per_image: Some(height),
            },
        },
        size,
    );
    queue.submit([encoder.finish()]);
    let (tx, rx) = std::sync::mpsc::channel();
    buffer
        .slice(..)
        .map_async(wgpu::MapMode::Read, move |r| tx.send(r).unwrap());
    device.poll(wgpu::PollType::wait_indefinitely()).unwrap();
    rx.recv().unwrap().unwrap();
    let mapped = buffer.slice(..).get_mapped_range().unwrap();
    let pixels: Vec<_> = mapped
        .chunks_exact(stride as usize)
        .flat_map(|line| line[..row as usize].iter().copied())
        .collect();
    image::save_buffer(path, &pixels, width, height, image::ColorType::Rgba8).unwrap();
}

#[test]
fn custom_inspector_shares_native_field_geometry_and_event_target() {
    for scale in [1, 2] {
        let mut app = fixture();
        let rects = |app: &mut EditorApp| {
            frame(app, scale).textures_delta.clear();
            let mut output = frame(app, scale);
            output.textures_delta.clear();
            ["Speed", "4.5", "Turn Speed", "12"].map(|text| {
                output
                    .shapes
                    .iter()
                    .find_map(|shape| match &shape.shape {
                        egui::Shape::Text(t) if t.galley.text() == text && t.pos.x > 1000. => {
                            Some(Rect::from_min_size(t.pos, t.galley.size()))
                        }
                        _ => None,
                    })
                    .unwrap_or_else(|| panic!("missing {text}"))
            })
        };
        let native = rects(&mut app);
        app.state.inspected_custom_gui.insert(
            "PlayerMovement".into(),
            serde_json::from_value(json!({
                "hasCustomEditor":true, "commands":[
                    {"kind":"float","id":"run","label":"Speed","value":4.5},
                    {"kind":"int","id":"turn","label":"Turn Speed","value":12}
                ]
            }))
            .unwrap(),
        );
        let custom = rects(&mut app);
        for (a, b) in native.iter().zip(custom) {
            assert_eq!(a.left(), b.left());
            assert_eq!(a.size(), b.size());
            assert_eq!(a.top() - native[0].top(), b.top() - custom[0].top());
        }
        let cmds = &mut app
            .state
            .inspected_custom_gui
            .get_mut("PlayerMovement")
            .unwrap()
            .commands;
        cmds[0].kind = "toggle".into();
        cmds[0].value = json!(false);
        cmds[1].kind = "toggle".into();
        cmds[1].enabled = false;
        frame(&mut app, scale).textures_delta.clear();
        for row in [3, 1] {
            let pos = pos2(custom[1].left(), custom[row].center().y);
            for pressed in [true, false] {
                let mut raw = input(scale);
                raw.events.extend([
                    egui::Event::PointerMoved(pos),
                    egui::Event::PointerButton {
                        pos,
                        pressed,
                        button: egui::PointerButton::Primary,
                        modifiers: egui::Modifiers::NONE,
                    },
                ]);
                app.ui_frame(raw).textures_delta.clear();
            }
            let native_ev = std::iter::from_fn(|| app.bridge.pop_native_read())
                .find(|q| matches!(q, NativeGuiRequest::InspectorCustomGuiEvents { .. }));
            assert!(
                app.bridge.pop_native_command().is_none(),
                "custom inspector interactions must not queue unrelated native mutations"
            );
            if row == 3 {
                assert!(native_ev.is_none());
            } else {
                match native_ev.expect("native custom inspector event") {
                    NativeGuiRequest::InspectorCustomGuiEvents {
                        comp_id, events, ..
                    } => {
                        assert_eq!(comp_id, "PlayerMovement");
                        assert_eq!(events.len(), 1);
                        assert_eq!(events[0].control_id, "run");
                        assert_eq!(events[0].kind, "change");
                        assert_eq!(events[0].value, json!(true));
                    }
                    other => panic!("unexpected native request: {other:?}"),
                }
            }
        }
    }
}

fn profile_fixture(tab: EditorTab) -> EditorApp {
    let mut app = fixture();
    app.layout.toggle_maximize_tab(tab);
    let s = &mut app.state;
    s.settings_active_section = crate::state::ProjectSettingsSection::Player;
    s.build_selected_platform = "Android".into();
    s.settings_page = Some(crate::panels::settings_assets::Page {
        key: "PlayerSettings",
        data: Some(Ok(json!({
            "AndroidBundleVersionCode":12,"androidStartInFullscreen":true,"androidResizeableActivity":true,
            "androidUseSwappy":true,"AndroidFilterTouchesWhenObscured":false,"androidRenderOutsideSafeArea":false
        }))),
    });

    s.build_settings_raw = json!({"scenes":[
        {"path":"Assets/Scenes/Intro.unity","exists":true,"enabled":true,"buildIndex":0},
        {"path":"Assets/Scenes/Main.unity","exists":true,"enabled":true,"buildIndex":1},
        {"path":"Assets/Scenes/Test.unity","exists":true,"enabled":false}
    ]});
    s.player_settings_raw = json!({"companyName":"Unbound Studio","productName":"Night Watch","bundleVersion":"1.0","defaultScreenWidth":1920,"defaultScreenHeight":1080,"fullScreenMode":"FullScreenWindow","runInBackground":false,"colorSpace":"Linear","scriptingDefineSymbols":{"Standalone":"DESKTOP","Android":"MOBILE","iOS":"TOUCH","Server":"","WebGL":""}});
    s.animator_controller_path = "Assets/Movement.controller".into();
    s.animator_controller_raw = json!({"path":"Assets/Movement.controller","layers":[{"name":"Base Layer","defaultState":"Idle","states":[
        {"name":"Idle","position":[230,120,0],"transitions":[{"to":"Run"}]},
        {"name":"Run","position":[490,120,0],"transitions":[{"to":"Idle"},{"to":"Jump"}]},
        {"name":"Jump","position":[490,260,0],"transitions":[{"to":"Fall"}]},
        {"name":"Fall","position":[230,260,0],"transitions":[{"to":"Idle"}]}
    ]},{"name":"Upper Body","states":[]}],"parameters":[{"name":"Speed","type":"Float","defaultFloat":1.5,"defaultBool":false,"defaultInt":0},{"name":"Grounded","type":"Bool","defaultBool":true,"defaultInt":0,"defaultFloat":0}]});
    app
}

fn label_rect(output: &egui::FullOutput, name: &str) -> Rect {
    output
        .shapes
        .iter()
        .rev()
        .find_map(|s| match &s.shape {
            egui::Shape::Text(t) if t.galley.text() == name => {
                let r = Rect::from_min_size(t.pos, t.galley.size());
                assert!(
                    s.clip_rect.contains(r.center()),
                    "clipped {name} at {r:?} in {:?}",
                    s.clip_rect
                );
                Some(r)
            }
            _ => None,
        })
        .unwrap_or_else(|| panic!("missing {name}"))
}

#[test]
fn editor_windows() {
    for (name, tab, labels) in [
        (
            "android",
            EditorTab::BuildSettings,
            vec!["Android", "MOBILE", "Build APK", "Scenes/Intro.unity"],
        ),
        (
            "ios",
            EditorTab::BuildSettings,
            vec!["iOS", "TOUCH", "Deployment Target"],
        ),
        (
            "player",
            EditorTab::ProjectSettings,
            vec!["Player", "Night Watch", "MOBILE"],
        ),
        (
            "animator",
            EditorTab::Animator,
            vec!["Idle", "Run", "Base Layer"],
        ),
        (
            "parameters",
            EditorTab::AnimatorParameter,
            vec!["Grounded", "Speed", "1.5"],
        ),
        (
            "progress",
            EditorTab::Progress,
            vec!["Script Compilation", "Player Build"],
        ),
    ] {
        let mut app = profile_fixture(tab);
        if name == "ios" {
            app.state.build_selected_platform = "iOS".into();
        }
        let mut output = frame(&mut app, 2);
        for _ in 0..2 {
            output.append(frame(&mut app, 2));
        }
        for label in labels {
            label_rect(&output, label);
        }
        if let Some(path) = std::env::var_os("UNBOUND_UI_CAPTURE").map(std::path::PathBuf::from) {
            let file = path.with_file_name(format!(
                "{}-{name}.png",
                path.file_stem().unwrap().to_string_lossy()
            ));
            capture(&mut app, output, 2688, 1680, &file);
        } else {
            output.textures_delta.clear();
        }
    }
}

fn interact_at(app: &mut EditorApp, p: egui::Pos2) {
    for pressed in [true, false] {
        let mut raw = input(2);
        raw.events.extend([
            egui::Event::PointerMoved(p),
            egui::Event::PointerButton {
                pos: p,
                pressed,
                button: egui::PointerButton::Primary,
                modifiers: egui::Modifiers::NONE,
            },
        ]);
        app.ui_frame(raw).textures_delta.clear();
    }
}

fn type_and_commit(app: &mut EditorApp, text: &str) {
    let mut raw = input(2);
    raw.events.push(egui::Event::Text(text.into()));
    app.ui_frame(raw).textures_delta.clear();
    let mut raw = input(2);
    raw.events.push(egui::Event::Key {
        key: egui::Key::Enter,
        physical_key: None,
        pressed: true,
        repeat: false,
        modifiers: egui::Modifiers::NONE,
    });
    app.ui_frame(raw).textures_delta.clear();
}

fn stable_frame(app: &mut EditorApp) -> egui::FullOutput {
    frame(app, 2).textures_delta.clear();
    let mut out = frame(app, 2);
    out.textures_delta.clear();
    out
}

#[test]
fn build_scene_and_target_edits_are_scoped_to_the_clicked_row() {
    let mut app = profile_fixture(EditorTab::BuildSettings);
    let out = stable_frame(&mut app);
    let scene = label_rect(&out, "Scenes/Main.unity");
    interact_at(&mut app, pos2(scene.left() - 30., scene.center().y));
    let cmd = app.bridge.pop_native_command().expect("toggle scene");
    assert_eq!(
        cmd.command,
        NativeGuiCommand::BuildSettingsSet {
            patch: json!({"setEnabled":[{"path":"Assets/Scenes/Main.unity","enabled":false}]}),
        }
    );
    interact_at(&mut app, label_rect(&out, "iOS").center());
    let out = stable_frame(&mut app);
    interact_at(
        &mut app,
        label_rect(&out, "TOUCH").right_center() + vec2(5., 0.),
    );
    type_and_commit(&mut app, ";DEBUG");
    let cmd = app
        .bridge
        .pop_native_command()
        .expect("change target setting");
    assert_eq!(
        cmd.command,
        NativeGuiCommand::PlayerSettingsSet {
            patch: json!({"buildTarget":"iOS","scriptingDefineSymbols":"TOUCH;DEBUG"}),
        }
    );
    assert!(app.bridge.pop_native_command().is_none());
}

#[test]
fn serialized_settings_load_once_and_reject_stale_responses() {
    use crate::state::ProjectSettingsSection;
    let mut app = profile_fixture(EditorTab::ProjectSettings);
    app.state.settings_search = "volume".into();
    stable_frame(&mut app);
    assert_eq!(
        app.state.settings_active_section,
        ProjectSettingsSection::Audio
    );
    let req = app.bridge.pop_native_read().unwrap();
    assert_eq!(
        req,
        NativeGuiRequest::ProjectSettings {
            key: "AudioManager",
            section: "asset".into(),
            asset_name: Some("AudioManager".into()),
        }
    );
    assert!(app.bridge.pop_native_read().is_none());
    for key in ["AudioManager", "TimeManager"] {
        let data = if key == "AudioManager" {
            json!({"properties":[{"propertyPath":"m_Volume","propertyType":"Float","value":1}]})
        } else {
            json!({})
        };
        app.apply_native_response(NativeGuiResponse::ProjectSettingsPage {
            key,
            result: Ok(data),
        });
    }
    let out = stable_frame(&mut app);
    let rect = label_rect(&out, "1.0");
    interact_at(&mut app, rect.center());
    let mut raw = input(2);
    raw.events.push(egui::Event::Key {
        key: egui::Key::A,
        physical_key: None,
        pressed: true,
        repeat: false,
        modifiers: egui::Modifiers::COMMAND,
    });
    app.ui_frame(raw).textures_delta.clear();
    type_and_commit(&mut app, "0.5");
    let cmd = app.bridge.pop_native_command().expect("volume edit");
    assert_eq!(
        cmd.command,
        NativeGuiCommand::ProjectSettingsSet {
            key: "AudioManager",
            section: "asset".into(),
            asset_name: Some("AudioManager".into()),
            property_path: Some("m_Volume".into()),
            values: json!(0.5),
        }
    );
    assert!(app.bridge.pop_native_command().is_none());
}

#[test]
fn settings_search_retains_focus_and_escape_cancels_value_edits() {
    use crate::state::ProjectSettingsSection;
    let mut app = profile_fixture(EditorTab::ProjectSettings);
    let out = stable_frame(&mut app);
    interact_at(&mut app, label_rect(&out, "Find settings").center());
    for ch in ["a", "n", "d", "r"] {
        let mut raw = input(2);
        raw.events.push(egui::Event::Text(ch.into()));
        app.ui_frame(raw).textures_delta.clear();
    }
    assert_eq!(app.state.settings_search, "andr");
    assert_eq!(
        app.state.settings_active_section,
        ProjectSettingsSection::Player
    );
    let out = stable_frame(&mut app);
    interact_at(&mut app, label_rect(&out, "MOBILE").center());
    let mut raw = input(2);
    raw.events.push(egui::Event::Text("BAD".into()));
    app.ui_frame(raw).textures_delta.clear();
    let mut raw = input(2);
    raw.events.push(egui::Event::Key {
        key: egui::Key::Escape,
        physical_key: None,
        pressed: true,
        repeat: false,
        modifiers: egui::Modifiers::NONE,
    });
    app.ui_frame(raw).textures_delta.clear();
    let out = stable_frame(&mut app);
    label_rect(&out, "MOBILE");
    assert!(app.bridge.pop_native_command().is_none());
}

#[test]
fn wide_editors_open_with_scene_and_preserve_user_docking() {
    let mut app = fixture();
    let layout = &mut app.layout;
    layout.focus_or_open(EditorTab::Hierarchy);
    layout.focus_or_open(EditorTab::BuildSettings);
    let path = |l: &EditorDockLayout, tab| l.dock_state.find_tab(&tab).unwrap().node_path();
    assert_eq!(
        path(layout, EditorTab::BuildSettings),
        path(layout, EditorTab::Scene)
    );
    layout.rearrange(DockAction::Join(
        EditorTab::BuildSettings,
        EditorTab::Project,
    ));
    layout.focus_or_open(EditorTab::BuildSettings);
    assert_eq!(
        path(layout, EditorTab::BuildSettings),
        path(layout, EditorTab::Project)
    );
}

#[test]
fn external_edits_are_coalesced_and_only_refresh_affected_windows() {
    let mut app = profile_fixture(EditorTab::Animator);
    app.state.settings_dirty = false;
    app.bridge.invalidate_editors("editor_camera_set");
    app.bridge.invalidate_editors("animator_controller_edit");
    app.bridge.invalidate_editors("animator_controller_edit");
    app.refresh_changed_editors();
    assert!(!app.state.settings_dirty);
    let read = app.bridge.pop_native_read().unwrap();
    assert_eq!(
        read,
        NativeGuiRequest::AnimatorControllerInspect {
            path: "Assets/Movement.controller".into(),
        }
    );
    app.bridge.invalidate_editors("project_settings_set");
    app.refresh_changed_editors();
    assert!(app.state.settings_dirty);
    assert!(app.bridge.pop_native_read().is_none());
    app.state.settings_dirty = false;
    app.bridge.invalidate_editors("undo");
    app.refresh_changed_editors();
    assert!(app.state.settings_dirty);
    assert!(matches!(
        app.bridge.pop_native_read().unwrap(),
        NativeGuiRequest::AnimatorControllerInspect { .. }
    ));
}

#[test]
fn script_order_reads_late_entries_and_commits_the_selected_path() {
    use crate::state::ProjectSettingsSection;
    let mut app = profile_fixture(EditorTab::ProjectSettings);
    app.state.settings_active_section = ProjectSettingsSection::ScriptExecutionOrder;
    stable_frame(&mut app);
    let req = app.bridge.pop_native_read().unwrap();
    assert_eq!(
        req,
        NativeGuiRequest::ProjectSettings {
            key: "scriptOrder",
            section: "scriptOrder".into(),
            asset_name: None,
        }
    );
    assert!(app.bridge.pop_native_read().is_none());
    let mut rows: Vec<_> = (0..120)
        .map(|i| json!({"path":format!("Assets/Script{i}.cs"),"order":0}))
        .collect();
    rows.push(json!({"path":"Assets/Gameplay/Script0.cs","order":-45}));
    app.apply_native_response(NativeGuiResponse::ProjectSettingsPage {
        key: "scriptOrder",
        result: Ok(json!({"scriptOrder":rows})),
    });
    let out = stable_frame(&mut app);
    let rect = label_rect(&out, "-45");
    interact_at(&mut app, rect.center());
    let mut raw = input(2);
    raw.events.push(egui::Event::Key {
        key: egui::Key::A,
        physical_key: None,
        pressed: true,
        repeat: false,
        modifiers: egui::Modifiers::COMMAND,
    });
    app.ui_frame(raw).textures_delta.clear();
    type_and_commit(&mut app, "-176");
    let edit = app.bridge.pop_native_command().unwrap();
    assert_eq!(
        edit.command,
        NativeGuiCommand::ProjectSettingsSet {
            key: "scriptOrder",
            section: "scriptOrder".into(),
            asset_name: None,
            property_path: None,
            values: json!({"path":"Assets/Gameplay/Script0.cs","order":-176}),
        }
    );
    assert!(app.bridge.pop_native_command().is_none());
}

#[test]
fn retina_hidpi_viewport_routing_preserves_picking_and_gizmo_coordinates() {
    let vp_logical = egui::Rect::from_min_size(egui::pos2(240.0, 88.0), egui::vec2(820.0, 520.0));

    // Standard 1.0x display
    let (rect_1x, tex_1x) = compute_viewport_routing_rect(vp_logical, 1.0);
    assert_eq!(rect_1x, [240.0, 88.0, 820.0, 520.0]);
    assert_eq!(tex_1x, (820, 520));

    // macOS Retina 2.0x display: physical origin & size scale by 2.0x exactly.
    let (rect_2x, tex_2x) = compute_viewport_routing_rect(vp_logical, 2.0);
    assert_eq!(rect_2x, [480.0, 176.0, 1640.0, 1040.0]);
    assert_eq!(tex_2x, (1640, 1040));

    // Verify picking coordinate remap at Retina 2.0x maps viewport center -> exact texture center.
    let click_logical = vp_logical.center();
    let click_phys_x = click_logical.x * 2.0;
    let click_phys_y = click_logical.y * 2.0;
    let sx = tex_2x.0 as f32 / rect_2x[2];
    let sy = tex_2x.1 as f32 / rect_2x[3];
    let engine_x = (click_phys_x - rect_2x[0]) * sx;
    let engine_y = (click_phys_y - rect_2x[1]) * sy;
    assert!((engine_x - tex_2x.0 as f32 * 0.5).abs() < 1e-3);
    assert!((engine_y - tex_2x.1 as f32 * 0.5).abs() < 1e-3);

    // 5K Retina (>4096 px physical width): GPU texture clamps to 4096, while viewport_rect_px
    // keeps unclamped physical width (4400) so picking at the right edge maps to 4096, not off-screen.
    let wide_5k = egui::Rect::from_min_size(egui::pos2(100.0, 60.0), egui::vec2(2200.0, 1200.0));
    let (rect_5k, tex_5k) = compute_viewport_routing_rect(wide_5k, 2.0);
    assert_eq!(tex_5k, (4096, 2400));
    assert_eq!(rect_5k, [200.0, 120.0, 4400.0, 2400.0]);
    let right_edge_phys = wide_5k.right() * 2.0;
    let mapped_right = (right_edge_phys - rect_5k[0]) * (tex_5k.0 as f32 / rect_5k[2]);
    assert!((mapped_right - 4096.0).abs() < 1e-3);

    // Invalid / non-finite scale safely falls back to 1.0x.
    let (rect_nan, tex_nan) = compute_viewport_routing_rect(vp_logical, f32::NAN);
    assert_eq!(rect_nan, rect_1x);
    assert_eq!(tex_nan, tex_1x);
}

#[test]
fn sync_populates_scene_label_and_avoids_hierarchy_dump_on_inspector_revision() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    shared.update_snapshot(|snap| {
        snap.open_scenes = json!([{ "name": "DemoScene", "isActive": true, "isDirty": true }]);
    });
    let bridge = EditorBridge::new(shared);
    let mut app = EditorApp::new(
        bridge.clone(),
        ThemePreset::Noir,
        Arc::new(AtomicBool::new(false)),
    );
    app.layout.apply_preset(LayoutPreset::Default);

    // Calling sync_from_shared_and_bridge(false) (as viewport_routing does before Frame 1 /
    // when macOS Metal surface is occluded) immediately enqueues initial hierarchy & asset loads
    // over the direct binary native-FFI channel (zero JSON-RPC tools!) and populates
    // active_scene_label() from StatusSnapshot before SceneTree arrives.
    app.sync_from_shared_and_bridge(false);
    assert_eq!(app.state.active_scene_label(), "DemoScene*");

    let mut initial_native = Vec::new();
    while let Some(req) = bridge.pop_native_read() {
        initial_native.push(req);
    }
    assert!(initial_native.contains(&NativeGuiRequest::Hierarchy));
    assert!(
        initial_native
            .iter()
            .any(|r| matches!(r, NativeGuiRequest::AssetList { .. }))
    );
    assert!(initial_native.contains(&NativeGuiRequest::TagsLayers));
    assert!(initial_native.contains(&NativeGuiRequest::MenuList {
        include_disabled: true,
    }));

    // Complete initial Hierarchy load so subsequent inspector revisions do not re-fetch Hierarchy.
    bridge.push_native_response(NativeGuiResponse::Hierarchy {
        scenes: vec![SceneTree {
            name: "DemoScene".into(),
            path: "Assets/DemoScene.unity".into(),
            is_loaded: true,
            is_active: true,
            roots: vec![GameObjectNode {
                id: "go:1:42".into(),
                instance_id: 42,
                name: "Actor".into(),
                active_self: true,
                active_in_hierarchy: true,
                components: vec![ComponentSummary {
                    id: "comp:1:43".into(),
                    type_name: "UnityEngine.Light".into(),
                    short_name: "Light".into(),
                    enabled: Some(true),
                }],
                ..Default::default()
            }],
            ..Default::default()
        }],
        elapsed: Duration::from_millis(1),
    });
    bridge.shared().update_snapshot(|snap| {
        snap.active_selection_id = Some("go:1:42".into());
        snap.selected_ids = vec!["go:1:42".into()];
    });
    app.sync_from_shared_and_bridge(false);
    while bridge.pop_native_command().is_some() {}
    while bridge.pop_native_read().is_some() {}
    // Complete in-flight inspector read before bumping inspector revision.
    bridge.push_native_response(NativeGuiResponse::InspectorTransform {
        go_id: "go:1:42".into(),
        transform: None,
    });
    app.sync_shared_and_responses(false);

    // Inspector-only revision (e.g. transform_set / property_set) refreshes Inspector over direct
    // binary FFI without triggering any Hierarchy refresh.
    app.state.hierarchy_dirty = false;
    app.state.inspector_dirty = false;
    bridge.bump_inspector_revision();
    app.sync_from_shared_and_bridge(false);
    let mut after_insp_native = Vec::new();
    while let Some(req) = bridge.pop_native_read() {
        after_insp_native.push(req);
    }
    assert!(after_insp_native.iter().any(|r| matches!(
        r,
        NativeGuiRequest::InspectorTransform {
            instance_id: 42,
            ..
        }
    )));
    assert!(after_insp_native.iter().any(|r| matches!(
        r,
        NativeGuiRequest::InspectorProps {
            instance_id: 43,
            ..
        }
    )));
    assert!(after_insp_native.iter().any(|r| matches!(
        r,
        NativeGuiRequest::InspectorCustomGui {
            instance_id: 43,
            ..
        }
    )));
    assert!(!after_insp_native.contains(&NativeGuiRequest::Hierarchy));
    assert!(bridge.pop_native_command().is_none());
}

#[test]
fn play_mode_no_hierarchy_polling_storm_when_revision_unchanged() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared.clone());
    let mut app = EditorApp::new(
        bridge.clone(),
        ThemePreset::Noir,
        Arc::new(AtomicBool::new(false)),
    );
    app.layout.apply_preset(LayoutPreset::Default);

    // Enter Play Mode and complete the initial Play Hierarchy load.
    shared.update_snapshot(|snap| {
        snap.is_playing = true;
        snap.is_paused = false;
        snap.session_generation = 2;
    });
    app.sync_from_shared_and_bridge(false);
    while bridge.pop_native_command().is_some() {}
    while bridge.pop_native_read().is_some() {}
    bridge.push_native_response(NativeGuiResponse::Hierarchy {
        scenes: vec![SceneTree {
            name: "Main".into(),
            is_loaded: true,
            is_active: true,
            roots: vec![node("Hero", vec![])],
            ..Default::default()
        }],
        elapsed: Duration::from_millis(2),
    });
    app.sync_from_shared_and_bridge(false);
    while bridge.pop_native_command().is_some() {}
    while bridge.pop_native_read().is_some() {}

    // Simulate 10 slow frames (each > 250 ms — the old death-spiral threshold) with ZERO
    // structural hierarchy changes: ZERO Hierarchy requests may fire!
    for _ in 0..10 {
        app.state.last_play_refresh = Instant::now() - Duration::from_secs(2);
        app.last_hierarchy_completed = Instant::now() - Duration::from_secs(2);
        app.sync_from_shared_and_bridge(false);
        while let Some(req) = bridge.pop_native_read() {
            assert_ne!(
                req,
                NativeGuiRequest::Hierarchy,
                "Steady Play Mode must never poll Hierarchy when hierarchy_revision is unchanged"
            );
        }
    }
}

#[test]
fn play_mode_refreshes_hierarchy_on_structural_revision_and_defers_when_hidden() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared.clone());
    let mut app = EditorApp::new(
        bridge.clone(),
        ThemePreset::Noir,
        Arc::new(AtomicBool::new(false)),
    );
    app.layout.apply_preset(LayoutPreset::Default);

    shared.update_snapshot(|snap| {
        snap.is_playing = true;
        snap.is_paused = false;
        snap.session_generation = 2;
    });
    app.sync_from_shared_and_bridge(false);
    while bridge.pop_native_read().is_some() {}
    bridge.push_native_response(NativeGuiResponse::Hierarchy {
        scenes: vec![SceneTree {
            name: "Main".into(),
            is_loaded: true,
            is_active: true,
            roots: vec![node("Hero", vec![])],
            ..Default::default()
        }],
        elapsed: Duration::from_millis(5),
    });
    app.sync_from_shared_and_bridge(false);
    while bridge.pop_native_read().is_some() {}

    // 1. Structural change in Play Mode with Hierarchy tab visible -> refreshes promptly once
    //    past cooldown, and in-flight guard blocks duplicate requests until completion.
    app.last_hierarchy_completed = Instant::now() - Duration::from_secs(1);
    bridge.bump_hierarchy_revision();
    app.sync_from_shared_and_bridge(false);
    let mut reads = Vec::new();
    while let Some(r) = bridge.pop_native_read() {
        reads.push(r);
    }
    assert!(reads.contains(&NativeGuiRequest::Hierarchy));

    // Another bump while previous Hierarchy read is still in flight must NOT queue a second one.
    bridge.bump_hierarchy_revision();
    app.sync_from_shared_and_bridge(false);
    while let Some(r) = bridge.pop_native_read() {
        assert_ne!(r, NativeGuiRequest::Hierarchy);
    }

    // Complete in-flight read (taking 100 ms -> adaptive cooldown = 1000 ms).
    bridge.push_native_response(NativeGuiResponse::Hierarchy {
        scenes: vec![SceneTree {
            name: "Main".into(),
            is_loaded: true,
            is_active: true,
            roots: vec![node("Hero", vec![]), node("Spawned", vec![])],
            ..Default::default()
        }],
        elapsed: Duration::from_millis(100),
    });
    app.sync_shared_and_responses(false);
    assert_eq!(
        play_hierarchy_cooldown(Duration::from_millis(100)),
        Duration::from_millis(1000)
    );
    assert_eq!(
        play_hierarchy_cooldown(Duration::from_millis(1)),
        Duration::from_millis(250)
    );
    assert_eq!(
        play_hierarchy_cooldown(Duration::from_secs(2)),
        Duration::from_millis(5000)
    );

    // 2. Maximize Game tab (hides Hierarchy) -> structural changes defer until restored!
    app.layout.toggle_maximize_tab(EditorTab::Game);
    assert!(!app.layout.is_tab_visible(&EditorTab::Hierarchy));
    app.last_hierarchy_completed = Instant::now() - Duration::from_secs(10);
    bridge.bump_hierarchy_revision();
    app.sync_from_shared_and_bridge(false);
    while let Some(r) = bridge.pop_native_read() {
        assert_ne!(
            r,
            NativeGuiRequest::Hierarchy,
            "Hidden Hierarchy tab must not fetch snapshots in Play Mode"
        );
    }

    // Restore layout -> deferred structural change flushes immediately!
    app.layout.restore_from_maximize();
    assert!(app.layout.is_tab_visible(&EditorTab::Hierarchy));
    app.sync_from_shared_and_bridge(false);
    let mut restored_reads = Vec::new();
    while let Some(r) = bridge.pop_native_read() {
        restored_reads.push(r);
    }
    assert!(restored_reads.contains(&NativeGuiRequest::Hierarchy));
}

#[test]
fn no_double_sync_dispatch_within_single_frame() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared.clone());
    let mut app = EditorApp::new(
        bridge.clone(),
        ThemePreset::Noir,
        Arc::new(AtomicBool::new(false)),
    );
    app.layout.apply_preset(LayoutPreset::Default);

    // Complete initial setup cleanly.
    app.sync_from_shared_and_bridge(false);
    while bridge.pop_native_command().is_some() {}
    while bridge.pop_native_read().is_some() {}
    bridge.push_native_response(NativeGuiResponse::Hierarchy {
        scenes: vec![SceneTree {
            name: "Main".into(),
            is_loaded: true,
            is_active: true,
            roots: vec![node("Root", vec![])],
            ..Default::default()
        }],
        elapsed: Duration::from_millis(1),
    });
    app.sync_shared_and_responses(false);
    app.pre_frame_dispatched = false;

    // Frame start (viewport_routing): dispatches once and marks `pre_frame_dispatched = true`.
    bridge.set_has_custom_windows(true);
    app.state.last_custom_window_poll = Instant::now() - Duration::from_secs(1);
    app.sync_from_shared_and_bridge(false);
    assert!(app.pre_frame_dispatched);
    let mut pre_reads = Vec::new();
    while let Some(r) = bridge.pop_native_read() {
        pre_reads.push(r);
    }
    assert_eq!(pre_reads, vec![NativeGuiRequest::CustomWindowsList]);

    // Simulate response arriving before render() in the same frame, with poll timer expired again
    // (as happens whenever a game frame takes > 250 ms).
    bridge.push_native_response(NativeGuiResponse::CustomWindowsList { windows: vec![] });
    app.state.last_custom_window_poll = Instant::now() - Duration::from_secs(1);

    // Post-frame (render): drains response, sees pre_frame_dispatched == true, does NOT dispatch a
    // second poll in the same frame, and resets pre_frame_dispatched for the next frame.
    app.sync_shared_and_responses(true);
    if !app.pre_frame_dispatched {
        app.dispatch_bridge_requests();
    }
    app.pre_frame_dispatched = false;
    assert!(
        bridge.pop_native_read().is_none(),
        "render() must not dispatch a second round of bridge polls in the same frame"
    );
}

#[test]
fn play_mode_never_enables_render_scene_in_play_when_scene_tab_hidden() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared.clone());
    let mut app = EditorApp::new(
        bridge.clone(),
        ThemePreset::Noir,
        Arc::new(AtomicBool::new(false)),
    );
    app.layout.apply_preset(LayoutPreset::Default);

    // In Edit Mode (Default layout), Scene tab is active and has a live viewport rect from the
    // previous frame.
    app.state.scene_viewport_rect = Some(Rect::from_min_size(pos2(0.0, 0.0), vec2(800.0, 600.0)));
    app.sync_from_shared_and_bridge(false);
    while bridge.pop_native_command().is_some() {}

    // Enter Play Mode (PlayFocused switches the shared Scene/Game leaf to Game immediately).
    // Even though scene_viewport_rect still holds last Edit frame's rect before ui_frame runs,
    // renderSceneInPlayMode must stay FALSE on Frame 1!
    shared.update_snapshot(|snap| {
        snap.is_playing = true;
        snap.is_paused = false;
    });
    app.sync_from_shared_and_bridge(false);
    assert!(!app.layout.is_tab_visible(&EditorTab::Scene));
    assert!(app.state.scene_viewport_rect.is_none());
    while let Some(cmd) = bridge.pop_native_command() {
        if let NativeGuiCommand::EditorCameraSet { patch } = cmd.command {
            assert_eq!(
                patch.render_scene_in_play_mode,
                Some(false),
                "Hidden Scene tab must NEVER enable renderSceneInPlayMode"
            );
        }
    }

    // Switching to TwoByThree (Scene and Game visible side-by-side) enables renderSceneInPlayMode.
    app.layout.apply_preset(LayoutPreset::TwoByThree);
    assert!(app.layout.is_tab_visible(&EditorTab::Scene));
    app.sync_from_shared_and_bridge(false);
    let mut saw_scene_on = false;
    while let Some(cmd) = bridge.pop_native_command() {
        if let NativeGuiCommand::EditorCameraSet { patch } = cmd.command
            && patch.render_scene_in_play_mode == Some(true)
        {
            saw_scene_on = true;
        }
    }
    assert!(saw_scene_on);

    // Maximizing Game hides Scene again -> immediately turns renderSceneInPlayMode back OFF.
    app.layout.toggle_maximize_tab(EditorTab::Game);
    assert!(!app.layout.is_tab_visible(&EditorTab::Scene));
    app.sync_from_shared_and_bridge(false);
    let mut saw_scene_off = false;
    while let Some(cmd) = bridge.pop_native_command() {
        if let NativeGuiCommand::EditorCameraSet { patch } = cmd.command
            && patch.render_scene_in_play_mode == Some(false)
        {
            saw_scene_off = true;
        }
    }
    assert!(saw_scene_off);
}

#[test]
fn zero_custom_window_and_hidden_stats_polling() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared);
    let mut app = EditorApp::new(
        bridge.clone(),
        ThemePreset::Noir,
        Arc::new(AtomicBool::new(false)),
    );
    app.layout.apply_preset(LayoutPreset::Default);

    // Default layout has no Profiler/FrameDebugger tab open and no custom EditorWindows open.
    app.state.last_custom_window_poll = Instant::now() - Duration::from_secs(5);
    app.last_runtime_stats_poll = Instant::now() - Duration::from_secs(5);
    app.sync_from_shared_and_bridge(false);
    while let Some(req) = bridge.pop_native_read() {
        assert_ne!(req, NativeGuiRequest::CustomWindowsList);
        assert_ne!(req, NativeGuiRequest::RuntimeStats);
    }

    // Opening Profiler tab + custom window flag triggers strictly native binary reads (zero JSON).
    app.layout.focus_or_open(EditorTab::Profiler);
    bridge.set_has_custom_windows(true);
    app.state.last_custom_window_poll = Instant::now() - Duration::from_secs(5);
    app.last_runtime_stats_poll = Instant::now() - Duration::from_secs(5);
    app.sync_from_shared_and_bridge(false);
    let mut native = Vec::new();
    while let Some(r) = bridge.pop_native_read() {
        native.push(r);
    }
    assert!(native.contains(&NativeGuiRequest::CustomWindowsList));
    assert!(native.contains(&NativeGuiRequest::RuntimeStats));
}

#[test]
fn console_error_pause_triggers_even_after_clear_and_error_in_same_tick() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared.clone());
    let mut app = EditorApp::new(
        bridge.clone(),
        ThemePreset::Noir,
        Arc::new(AtomicBool::new(false)),
    );
    app.layout.apply_preset(LayoutPreset::Default);
    app.state.console_error_pause = true;

    // Seed one pre-existing error before Play Mode starts.
    shared.push_log_level(unbound_mcp::ConsoleLevel::Error, "Pre-existing error");
    shared.update_snapshot(|snap| {
        snap.is_playing = true;
        snap.is_paused = false;
    });
    app.sync_from_shared_and_bridge(false);
    while bridge.pop_native_command().is_some() {}
    while bridge.pop_native_read().is_some() {}

    // A Warning must NOT trigger Error Pause.
    shared.push_log_level(unbound_mcp::ConsoleLevel::Warning, "Harmless warning");
    app.sync_from_shared_and_bridge(false);
    while let Some(cmd) = bridge.pop_native_command() {
        assert_ne!(cmd.command, NativeGuiCommand::PlayPause);
    }
    while bridge.pop_native_read().is_some() {}

    // Clear console and push a brand-new Error in the same tick (error count stays 1 -> 1).
    shared.console_clear();
    shared.push_log_level(
        unbound_mcp::ConsoleLevel::Error,
        "New runtime error after clear",
    );
    app.sync_from_shared_and_bridge(false);

    let mut paused = false;
    while let Some(cmd) = bridge.pop_native_command() {
        if cmd.command == NativeGuiCommand::PlayPause {
            paused = true;
        }
    }
    assert!(
        paused,
        "console_error_pause must trigger via monotonic seq even when error count stays equal"
    );
}

#[test]
fn virtualized_large_hierarchy_and_project_render_without_rebuilding_each_frame() {
    let mut app = fixture();
    let mut roots = Vec::with_capacity(1500);
    for i in 0..1500 {
        roots.push(GameObjectNode {
            id: format!("go:{i}"),
            name: format!("Actor_{i:04}"),
            active_self: true,
            active_in_hierarchy: true,
            ..Default::default()
        });
    }
    app.state.scenes = vec![SceneTree {
        name: "Stress".into(),
        path: "Assets/Stress.unity".into(),
        is_loaded: true,
        is_active: true,
        roots,
        ..Default::default()
    }];
    app.state.hierarchy_cache_version += 1;

    let mut assets = Vec::with_capacity(1500);
    for i in 0..1500 {
        assets.push(AssetEntry {
            path: format!("Assets/Props/Prop_{i:04}.prefab"),
            name: format!("Prop_{i:04}.prefab"),
            asset_type: "UnityEngine.GameObject".into(),
            short_type: "Prefab".into(),
            parent_folder: "Assets/Props".into(),
            ..Default::default()
        });
    }
    app.state.assets = assets;
    app.state.rebuild_asset_index();
    app.state.project_folder_children = build_project_folder_children(&app.state.assets);
    app.state.assets_cache_version += 1;
    app.state.project_layout = crate::state::ProjectBrowserLayout::OneColumn;
    app.state
        .project_expanded_folders
        .insert("Assets/Props".into());
    app.state.project_expanded_version += 1;

    // Render 5 steady frames: both Hierarchy and Project caches build once and stay warm.
    let mut last_out = app.ui_frame(input(2));
    last_out.textures_delta.clear();
    for _ in 0..4 {
        last_out = app.ui_frame(input(2));
        last_out.textures_delta.clear();
    }
    assert_eq!(app.state.hierarchy_flat_cache.rebuild_count, 1);
    assert_eq!(app.state.hierarchy_flat_cache.rows.len(), 1501);
    assert_eq!(app.state.project_one_col_cache.rebuild_count, 1);
    assert_eq!(app.state.project_one_col_cache.rows.len(), 1502);

    // Verify Hierarchy show_rows uses exact ROW_HEIGHT (22.0 px) stride without outer spacing drift.
    let r0 = label_rect(&last_out, "Actor_0000");
    let r1 = label_rect(&last_out, "Actor_0001");
    assert!(
        (r1.center().y - r0.center().y - 22.0).abs() < 0.2,
        "Hierarchy row stride drifted from ROW_HEIGHT: {}",
        r1.center().y - r0.center().y
    );

    // Verify hierarchy_scroll_to_id lands accurately on row 500 in a 1500-row virtualized tree.
    app.state.hierarchy_scroll_to_id = Some("go:500".into());
    let mut scrolled = app.ui_frame(input(2));
    scrolled.textures_delta.clear();
    let r500 = label_rect(&scrolled, "Actor_0500");
    let r501 = label_rect(&scrolled, "Actor_0501");
    assert!(
        (r501.center().y - r500.center().y - 22.0).abs() < 0.2,
        "Scrolled Hierarchy row stride drifted from ROW_HEIGHT: {}",
        r501.center().y - r500.center().y
    );
}

#[test]
fn editor_settings_play_mode_ram_cache_toggle_round_trip() {
    use crate::state::ProjectSettingsSection;

    let mut app = profile_fixture(EditorTab::ProjectSettings);
    let out = stable_frame(&mut app);
    interact_at(&mut app, label_rect(&out, "Find settings").center());
    let mut raw = input(2);
    raw.events.push(egui::Event::Text("ram cache".into()));
    app.ui_frame(raw).textures_delta.clear();
    stable_frame(&mut app);

    assert_eq!(
        app.state.settings_active_section,
        ProjectSettingsSection::Editor
    );
    let req = app
        .bridge
        .pop_native_read()
        .expect("project_settings_get for editor");
    assert_eq!(
        req,
        NativeGuiRequest::ProjectSettings {
            key: "editor",
            section: "editor".into(),
            asset_name: None,
        }
    );
    assert!(app.bridge.pop_native_read().is_none());

    // Omitted playModeRamCache must default to OFF (false) and remain clickable when Override Reloads is OFF.
    app.apply_native_response(NativeGuiResponse::ProjectSettingsPage {
        key: "editor",
        result: Ok(json!({
            "editor": {
                "enterPlayModeOptionsEnabled": false,
                "enterPlayModeOptions": "None",
                "enterPlayModeOptionsValue": 0
            }
        })),
    });
    let out = stable_frame(&mut app);
    let toggle_rect = label_rect(&out, "Play Mode RAM Cache (Optional)");
    interact_at(&mut app, toggle_rect.center());

    let set_on = app
        .bridge
        .pop_native_command()
        .expect("toggle RAM cache ON");
    assert_eq!(
        set_on.command,
        NativeGuiCommand::ProjectSettingsSet {
            key: "editor",
            section: "editor".into(),
            asset_name: None,
            property_path: None,
            values: json!({ "playModeRamCache": true }),
        }
    );
    assert!(app.bridge.pop_native_command().is_none());

    // ProjectSettingsWritten("editor") updates live state immediately without re-fetching.
    app.apply_native_response(NativeGuiResponse::ProjectSettingsWritten {
        key: "editor",
        data: json!({
            "editor": {
                "enterPlayModeOptionsEnabled": false,
                "enterPlayModeOptions": "None",
                "enterPlayModeOptionsValue": 0,
                "playModeRamCache": true
            }
        }),
    });
    let out = stable_frame(&mut app);
    assert!(
        app.bridge.pop_native_read().is_none(),
        "ProjectSettingsWritten(editor) should update live page data without refetching"
    );
    assert_eq!(
        app.state
            .settings_page
            .as_ref()
            .and_then(|p| p.data.as_ref())
            .and_then(|r| r.as_ref().ok())
            .and_then(|v| v.get("playModeRamCache"))
            .and_then(|v| v.as_bool()),
        Some(true)
    );

    // Toggle OFF and verify mutation payload + immediate live state reflection.
    let toggle_rect = label_rect(&out, "Play Mode RAM Cache (Optional)");
    interact_at(&mut app, toggle_rect.center());
    let set_off = app
        .bridge
        .pop_native_command()
        .expect("toggle RAM cache OFF");
    assert_eq!(
        set_off.command,
        NativeGuiCommand::ProjectSettingsSet {
            key: "editor",
            section: "editor".into(),
            asset_name: None,
            property_path: None,
            values: json!({ "playModeRamCache": false }),
        }
    );
    app.apply_native_response(NativeGuiResponse::ProjectSettingsWritten {
        key: "editor",
        data: json!({
            "editor": {
                "enterPlayModeOptionsEnabled": false,
                "enterPlayModeOptions": "None",
                "enterPlayModeOptionsValue": 0,
                "playModeRamCache": false
            }
        }),
    });
    stable_frame(&mut app);
    assert!(app.bridge.pop_native_read().is_none());
    assert!(app.bridge.pop_native_command().is_none());
    assert_eq!(
        app.state
            .settings_page
            .as_ref()
            .and_then(|p| p.data.as_ref())
            .and_then(|r| r.as_ref().ok())
            .and_then(|v| v.get("playModeRamCache"))
            .and_then(|v| v.as_bool()),
        Some(false)
    );

    // Control: while playing, Project Settings -> Editor is disabled and emits no mutation.
    app.state.status.is_playing = true;
    let out = stable_frame(&mut app);
    let toggle_rect = label_rect(&out, "Play Mode RAM Cache (Optional)");
    interact_at(&mut app, toggle_rect.center());
    assert!(app.bridge.pop_native_command().is_none());
}

#[test]
fn hierarchy_click_selection_never_flickers_back_on_stale_status_snapshot() {
    let mut app = fixture();
    // Initial status snapshot agrees with item A ("Player").
    app.bridge.shared().update_snapshot(|snap| {
        snap.phase = unbound_mcp::SessionPhase::Edit;
        snap.selected_ids = vec!["Player".into()];
        snap.active_selection_id = Some("Player".into());
    });
    let out = stable_frame(&mut app);
    assert_eq!(app.state.selected_ids, vec!["Player"]);

    // Click item B ("Main Camera") in Hierarchy.
    let target_rect = label_rect(&out, "Main Camera");
    interact_at(&mut app, target_rect.center());

    let queued = app
        .bridge
        .pop_native_command()
        .expect("Hierarchy click should enqueue EditorSelectionSet");
    let seq = queued
        .selection_seq
        .expect("EditorSelectionSet must carry monotonic selection_seq");
    assert_eq!(app.state.selected_ids, vec!["Main Camera"]);
    assert_eq!(
        app.state.active_selection_id.as_deref(),
        Some("Main Camera")
    );
    assert!(app.bridge.has_pending_selection_command());

    // Simulate next GUI frame BEFORE EditSession executes EditorSelectionSet:
    // SharedState still carries stale item A ("Player").
    app.sync_from_shared_and_bridge(false);
    assert_eq!(
        app.state.selected_ids,
        vec!["Main Camera"],
        "Stale ReadStatus snapshot must NEVER revert optimistic selection back to previous item"
    );
    assert_eq!(
        app.state.active_selection_id.as_deref(),
        Some("Main Camera")
    );

    // Now simulate EditSession finishing EditorSelectionSet, syncing status, and acking seq.
    app.bridge.shared().update_snapshot(|snap| {
        snap.selected_ids = vec!["Main Camera".into()];
        snap.active_selection_id = Some("Main Camera".into());
    });
    app.bridge.ack_selection_seq(seq);
    assert!(!app.bridge.has_pending_selection_command());
    app.sync_from_shared_and_bridge(false);
    assert_eq!(app.state.selected_ids, vec!["Main Camera"]);

    // Control: once acked, an external selection change (e.g. Scene View pick) applies immediately.
    app.bridge.shared().update_snapshot(|snap| {
        snap.selected_ids = vec!["Follow Camera".into()];
        snap.active_selection_id = Some("Follow Camera".into());
    });
    app.sync_from_shared_and_bridge(false);
    assert_eq!(app.state.selected_ids, vec!["Follow Camera"]);
    assert_eq!(
        app.state.active_selection_id.as_deref(),
        Some("Follow Camera")
    );
}

#[test]
fn prefab_stage_hierarchy_header_emits_save_and_close_and_handles_readonly_model() {
    let mut app = fixture();
    // 1. Editable .prefab stage (dirty, Auto Save OFF): shows "<", "Player.prefab*", and enabled "Save".
    app.bridge.shared().update_snapshot(|snap| {
        snap.phase = unbound_mcp::SessionPhase::Edit;
        snap.prefab_stage_asset_path = Some("Assets/Prefabs/Player.prefab".into());
        snap.prefab_stage_read_only = false;
        snap.prefab_stage_dirty = true;
        snap.prefab_stage_auto_save = false;
        snap.selected_ids = vec!["Player".into()];
        snap.active_selection_id = Some("Player".into());
    });
    app.sync_from_shared_and_bridge(false);
    let out = stable_frame(&mut app);
    while app.bridge.pop_native_command().is_some() {}
    let _ = label_rect(&out, "Player.prefab*");
    let save_rect = label_rect(&out, "Save");
    interact_at(&mut app, save_rect.center());
    let save_cmd = app
        .bridge
        .pop_native_command()
        .expect("Save button should emit PrefabEditSave");
    assert_eq!(save_cmd.command, NativeGuiCommand::PrefabEditSave);

    // Clean stage: "<" emits PrefabEditClose without modal, and Save button is disabled.
    app.bridge.shared().update_snapshot(|snap| {
        snap.prefab_stage_dirty = false;
    });
    app.sync_from_shared_and_bridge(false);
    let out_clean = stable_frame(&mut app);
    while app.bridge.pop_native_command().is_some() {}
    let save_rect_clean = label_rect(&out_clean, "Save");
    interact_at(&mut app, save_rect_clean.center());
    assert!(
        app.bridge.pop_native_command().is_none(),
        "Save button must be disabled when Prefab Stage is clean"
    );

    let back_rect = label_rect(&out_clean, "<");
    interact_at(&mut app, back_rect.center());
    let close_cmd = app
        .bridge
        .pop_native_command()
        .expect("< button should emit PrefabEditClose");
    assert_eq!(
        close_cmd.command,
        NativeGuiCommand::PrefabEditClose {
            save_before_exit: false
        }
    );

    // 2. Read-only Model (.fbx) stage: shows "Read-Only" & "Importer" instead of "Save".
    app.bridge.shared().update_snapshot(|snap| {
        snap.prefab_stage_asset_path = Some("Assets/Models/Character.fbx".into());
        snap.prefab_stage_read_only = true;
        snap.prefab_stage_dirty = false;
    });
    app.sync_from_shared_and_bridge(false);
    let out = stable_frame(&mut app);
    let _ = label_rect(&out, "Character.fbx");
    let _ = label_rect(&out, "Read-Only");
    let importer_rect = label_rect(&out, "Importer");
    interact_at(&mut app, importer_rect.center());
    assert_eq!(
        app.state.selected_asset_path.as_deref(),
        Some("Assets/Models/Character.fbx")
    );
}

fn render_inspector_panel_standalone(
    app: &mut EditorApp,
    width: f32,
    height: f32,
) -> egui::FullOutput {
    let mut raw = RawInput {
        screen_rect: Some(Rect::from_min_size(pos2(0., 0.), vec2(width, height))),
        time: Some(1.),
        ..Default::default()
    };
    raw.viewports
        .get_mut(&egui::ViewportId::ROOT)
        .unwrap()
        .native_pixels_per_point = Some(2.0);
    let mut out = egui::FullOutput::default();
    for _ in 0..3 {
        let step = app.ctx.run_ui(raw.clone(), |ui| {
            egui::CentralPanel::default()
                .frame(egui::Frame::NONE.fill(app.state.theme.panel))
                .show(ui, |ui| {
                    crate::panels::inspector::show(ui, &mut app.state, &app.bridge);
                });
        });
        out.append(step);
    }
    out
}

fn assert_no_horizontal_text_overlap(out: &egui::FullOutput, context: &str) {
    let texts: Vec<(String, Rect)> = out
        .shapes
        .iter()
        .filter_map(|s| match &s.shape {
            egui::Shape::Text(t) if !t.galley.text().trim().is_empty() => Some((
                t.galley.text().to_owned(),
                Rect::from_min_size(t.pos, t.galley.size()),
            )),
            _ => None,
        })
        .collect();
    for i in 0..texts.len() {
        for j in (i + 1)..texts.len() {
            let (ref a_txt, a) = texts[i];
            let (ref b_txt, b) = texts[j];
            let inter = a.intersect(b);
            if inter.width() > 1.5 && inter.height() > 2.0 {
                panic!(
                    "{context}: text overlap between {:?} ({a:?}) and {:?} ({b:?}) -> inter={inter:?}",
                    a_txt, b_txt
                );
            }
        }
    }
}

#[test]
fn inspector_parity_rect_transform_reorderable_list_and_builtins() {
    let capture_dir =
        std::env::var_os("UNBOUND_UI_INSPECTOR_CAPTURE_DIR").map(std::path::PathBuf::from);
    if let Some(dir) = &capture_dir {
        let _ = std::fs::create_dir_all(dir);
    }

    let make_prop = |name: &str, kind: &str, type_name: &str, value: Value| SerializedProp {
        name: name.into(),
        property_path: name.into(),
        property_type: kind.into(),
        type_name: type_name.into(),
        is_array: value.is_array(),
        value,
        ..Default::default()
    };

    // 1. Materials ReorderableList + MeshRenderer at narrow (280px/288px) and wide (480px) widths.
    for (tag, width, can_capture) in [
        ("narrow_280", 280.0f32, false),
        ("narrow_288", 288.0f32, true),
        ("wide_480", 480.0f32, true),
    ] {
        let mut app = fixture();
        let mut prop_go = node("MeshProp", vec![]);
        prop_go.components = vec![
            component("Transform"),
            component("MeshFilter"),
            component("MeshRenderer"),
        ];
        app.state.scenes = vec![SceneTree {
            name: "DemoScene".into(),
            is_active: true,
            is_loaded: true,
            roots: vec![prop_go],
            ..Default::default()
        }];
        app.state.selected_ids = vec!["MeshProp".into()];
        app.state.active_selection_id = Some("MeshProp".into());
        app.state.inspected_component_props.clear();
        app.state.inspected_component_props.insert(
            "MeshFilter".into(),
            vec![make_prop(
                "m_Mesh",
                "ObjectReference",
                "PPtr<Mesh>",
                json!({ "name": "PropMesh_LOD0" }),
            )],
        );
        app.state.inspected_component_props.insert(
            "MeshRenderer".into(),
            vec![
                make_prop(
                    "m_Materials",
                    "Generic",
                    "PPtr<Material>",
                    json!([
                        { "name": "StandardMetalShader" },
                        { "name": "RimGlowOverlay" }
                    ]),
                ),
                make_prop(
                    "m_CastShadows",
                    "Enum",
                    "ShadowCastingMode",
                    json!({ "index": 1, "value": 1, "name": "On", "enumNames": ["Off", "On", "TwoSided", "ShadowsOnly"] }),
                ),
                make_prop("m_ReceiveShadows", "Boolean", "bool", json!(true)),
            ],
        );

        let mut out = render_inspector_panel_standalone(&mut app, width, 420.0);
        let elem0 = label_rect(&out, "Element 0");
        let mat0 = label_rect(&out, "StandardMetalShader");
        assert!(
            mat0.left() >= elem0.right() - 0.5,
            "Materials Element 0 overlaps Material field at width={width}: elem0={elem0:?}, mat0={mat0:?}"
        );
        let _ = label_rect(&out, "+");
        assert_no_horizontal_text_overlap(&out, &format!("Materials {tag}"));
        if can_capture && let Some(dir) = &capture_dir {
            capture(
                &mut app,
                out,
                (width as u32) * 2,
                420 * 2,
                &dir.join(format!("materials_{tag}.png")),
            );
        } else {
            out.textures_delta.clear();
        }
    }

    // 2. RectTransform (both anchored & stretched modes) — never duplicates Transform card!
    for (tag, anchor_min, anchor_max, expect_labels) in [
        (
            "rect_anchored",
            [0.5, 0.5],
            [0.5, 0.5],
            vec![
                "Rect Transform",
                "Pos X",
                "Pos Y",
                "Pos Z",
                "Width",
                "Height",
                "Pivot",
            ],
        ),
        (
            "rect_stretched",
            [0.0, 0.0],
            [1.0, 1.0],
            vec![
                "Rect Transform",
                "Left",
                "Top",
                "Pos Z",
                "Right",
                "Bottom",
                "stretch",
            ],
        ),
    ] {
        let mut app = fixture();
        let mut ui_go = node("HudBanner", vec![]);
        ui_go.components = vec![
            component("RectTransform"),
            ComponentSummary {
                id: "Image".into(),
                short_name: "Image".into(),
                type_name: "UnityEngine.UI.Image".into(),
                enabled: Some(true),
                ..Default::default()
            },
        ];
        app.state.scenes = vec![SceneTree {
            name: "DemoScene".into(),
            is_active: true,
            is_loaded: true,
            roots: vec![ui_go],
            ..Default::default()
        }];
        app.state.selected_ids = vec!["HudBanner".into()];
        app.state.active_selection_id = Some("HudBanner".into());
        app.state.inspected_transform = Some(TransformData {
            go_id: "HudBanner".into(),
            local_position: [0.0, 0.0, 0.0],
            local_euler_angles: [0.0, 0.0, 0.0],
            local_scale: [1.0, 1.0, 1.0],
            ..Default::default()
        });
        app.state.inspected_component_props.clear();
        app.state.inspected_component_props.insert(
            "RectTransform".into(),
            vec![
                make_prop(
                    "m_AnchorMin",
                    "Vector2",
                    "Vector2f",
                    json!({"x": anchor_min[0], "y": anchor_min[1]}),
                ),
                make_prop(
                    "m_AnchorMax",
                    "Vector2",
                    "Vector2f",
                    json!({"x": anchor_max[0], "y": anchor_max[1]}),
                ),
                make_prop(
                    "m_AnchoredPosition",
                    "Vector2",
                    "Vector2f",
                    json!({"x": 16.0, "y": -24.0}),
                ),
                make_prop(
                    "m_SizeDelta",
                    "Vector2",
                    "Vector2f",
                    json!({"x": 240.0, "y": 64.0}),
                ),
                make_prop(
                    "m_Pivot",
                    "Vector2",
                    "Vector2f",
                    json!({"x": 0.5, "y": 0.5}),
                ),
            ],
        );
        app.state.inspected_component_props.insert(
            "Image".into(),
            vec![
                make_prop("m_Sprite", "ObjectReference", "PPtr<Sprite>", json!({"name": "UI_Panel_9Slice"})),
                make_prop("m_Color", "Color", "ColorRGBA", json!({"r": 0.2, "g": 0.6, "b": 1.0, "a": 0.9})),
                make_prop("m_RaycastTarget", "Boolean", "bool", json!(true)),
                make_prop("m_Type", "Enum", "Image.Type", json!({"index": 3, "value": 3, "name": "Filled", "enumNames": ["Simple", "Sliced", "Tiled", "Filled"]})),
                make_prop("m_FillMethod", "Enum", "Image.FillMethod", json!({"index": 0, "value": 0, "name": "Horizontal"})),
                make_prop("m_FillAmount", "Float", "float", json!(0.75)),
            ],
        );

        let mut out = render_inspector_panel_standalone(&mut app, 384.0, 560.0);
        for lbl in expect_labels {
            let _ = label_rect(&out, lbl);
        }
        // Verify Transform card was replaced (no duplicate "Transform" heading).
        let dup_tf = out
            .shapes
            .iter()
            .any(|s| matches!(&s.shape, egui::Shape::Text(t) if t.galley.text() == "Transform"));
        assert!(
            !dup_tf,
            "RectTransform must replace Transform card, not duplicate it"
        );
        assert_no_horizontal_text_overlap(&out, tag);
        if let Some(dir) = &capture_dir {
            capture(
                &mut app,
                out,
                384 * 2,
                560 * 2,
                &dir.join(format!("{tag}.png")),
            );
        } else {
            out.textures_delta.clear();
        }
    }

    // 3. Camera + Light + Rigidbody + AudioSource built-in inspectors.
    {
        let mut app = fixture();
        let mut rig = node("SceneRig", vec![]);
        rig.components = vec![
            component("Transform"),
            component("Camera"),
            component("Light"),
            component("Rigidbody"),
            component("AudioSource"),
        ];
        app.state.scenes = vec![SceneTree {
            name: "DemoScene".into(),
            is_active: true,
            is_loaded: true,
            roots: vec![rig],
            ..Default::default()
        }];
        app.state.selected_ids = vec!["SceneRig".into()];
        app.state.active_selection_id = Some("SceneRig".into());
        app.state.inspector_collapsed_comps.clear();
        app.state.inspected_component_props.clear();
        app.state.inspected_component_props.insert(
            "Camera".into(),
            vec![
                make_prop(
                    "m_ClearFlags",
                    "Enum",
                    "CameraClearFlags",
                    json!({"index": 0, "value": 1, "name": "Skybox"}),
                ),
                make_prop(
                    "m_BackGroundColor",
                    "Color",
                    "ColorRGBA",
                    json!({"r": 0.19, "g": 0.3, "b": 0.47, "a": 1.0}),
                ),
                make_prop("m_CullingMask", "LayerMask", "BitField", json!(-1)),
                make_prop("orthographic", "Boolean", "bool", json!(false)),
                make_prop("field of view", "Float", "float", json!(60.0)),
                make_prop("near clip plane", "Float", "float", json!(0.3)),
                make_prop("far clip plane", "Float", "float", json!(1000.0)),
                make_prop("m_Depth", "Float", "float", json!(-1.0)),
                make_prop("m_HDR", "Boolean", "bool", json!(true)),
                make_prop("m_AllowMSAA", "Boolean", "bool", json!(true)),
            ],
        );
        app.state.inspected_component_props.insert(
            "Light".into(),
            vec![
                make_prop(
                    "m_Type",
                    "Enum",
                    "LightType",
                    json!({"index": 0, "value": 0, "name": "Spot"}),
                ),
                make_prop("m_Range", "Float", "float", json!(18.0)),
                make_prop("m_SpotAngle", "Float", "float", json!(42.0)),
                make_prop(
                    "m_Color",
                    "Color",
                    "ColorRGBA",
                    json!({"r": 1.0, "g": 0.94, "b": 0.82, "a": 1.0}),
                ),
                make_prop("m_Intensity", "Float", "float", json!(2.5)),
            ],
        );
        app.state.inspected_component_props.insert(
            "Rigidbody".into(),
            vec![
                make_prop("m_Mass", "Float", "float", json!(1.5)),
                make_prop("m_Drag", "Float", "float", json!(0.2)),
                make_prop("m_AngularDrag", "Float", "float", json!(0.05)),
                make_prop("m_UseGravity", "Boolean", "bool", json!(true)),
                make_prop("m_IsKinematic", "Boolean", "bool", json!(false)),
                make_prop(
                    "m_Interpolate",
                    "Enum",
                    "RigidbodyInterpolation",
                    json!({"index": 1, "value": 1, "name": "Interpolate"}),
                ),
                make_prop(
                    "m_CollisionDetection",
                    "Enum",
                    "CollisionDetectionMode",
                    json!({"index": 1, "value": 1, "name": "Continuous"}),
                ),
                make_prop("m_Constraints", "Integer", "int", json!(112)), // FreezeRotation X|Y|Z
            ],
        );
        app.state.inspected_component_props.insert(
            "AudioSource".into(),
            vec![
                make_prop(
                    "m_Resource",
                    "ObjectReference",
                    "PPtr<AudioResource>",
                    json!({"name": "AmbienceLoop"}),
                ),
                make_prop("m_PlayOnAwake", "Boolean", "bool", json!(true)),
                make_prop("Loop", "Boolean", "bool", json!(true)),
                make_prop("Priority", "Integer", "int", json!(128)),
                make_prop("m_Volume", "Float", "float", json!(0.8)),
                make_prop("m_Pitch", "Float", "float", json!(1.0)),
                make_prop("Pan2D", "Float", "float", json!(0.0)),
            ],
        );

        let mut out = render_inspector_panel_standalone(&mut app, 384.0, 1280.0);
        for lbl in [
            "Projection",
            "Field of View",
            "Clipping Planes",
            "Spot Angle",
            "Freeze Position",
            "Freeze Rotation",
            "Audio Resource",
            "Stereo Pan",
        ] {
            let _ = label_rect(&out, lbl);
        }
        assert_no_horizontal_text_overlap(&out, "builtins_camera_light_rb_audio");
        if let Some(dir) = &capture_dir {
            capture(
                &mut app,
                out,
                384 * 2,
                1280 * 2,
                &dir.join("builtins_camera_light_rb_audio.png"),
            );
        } else {
            out.textures_delta.clear();
        }
    }

    // 4. Prefab Stage Hierarchy + Inspector full workspace screenshot capture.
    if let Some(dir) = &capture_dir {
        let mut app = fixture();
        app.state.scenes = vec![SceneTree {
            name: "Player".into(),
            path: "Assets/Prefabs/Player.prefab".into(),
            is_active: true,
            is_loaded: true,
            roots: vec![node(
                "Player",
                vec![node("Model", vec![]), node("Rig", vec![])],
            )],
            ..Default::default()
        }];
        app.bridge.shared().update_snapshot(|snap| {
            snap.phase = unbound_mcp::SessionPhase::Edit;
            snap.prefab_stage_asset_path = Some("Assets/Prefabs/Player.prefab".into());
            snap.prefab_stage_read_only = false;
            snap.prefab_stage_dirty = true;
            snap.selected_ids = vec!["Player".into()];
            snap.active_selection_id = Some("Player".into());
        });
        app.sync_from_shared_and_bridge(false);
        let mut out = frame(&mut app, 2);
        for _ in 0..2 {
            out.append(frame(&mut app, 2));
        }
        capture(
            &mut app,
            out,
            1344 * 2,
            840 * 2,
            &dir.join("prefab_stage_workspace.png"),
        );
    }
}

#[test]
fn play_mode_viewport_routing_supports_scene_nav_without_leaking_to_game() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared.clone());
    let mut app = EditorApp::new(bridge, ThemePreset::Noir, Arc::new(AtomicBool::new(false)));
    app.state.status.is_playing = true;

    let scene_rect = Rect::from_min_size(pos2(10.0, 40.0), vec2(600.0, 500.0));
    let game_rect = Rect::from_min_size(pos2(620.0, 40.0), vec2(800.0, 450.0));

    // 1. Only Scene tab visible + hovered during Play Mode -> routes pointer & scroll to Scene View.
    app.state.scene_viewport_rect = Some(scene_rect);
    app.state.game_viewport_rect = None;
    app.state.scene_viewport_hovered = true;
    app.state.game_viewport_hovered = false;
    app.state.scene_viewport_focused = true;
    app.state.game_viewport_focused = false;
    app.state.active_viewport_kind = ActiveViewportKind::Scene;
    let r = app.compute_viewport_routing(1.0, (1440, 900));
    assert!(r.scene_view_input);
    assert!(r.pass_pointer_to_engine);
    assert!(r.pass_scroll_to_engine);
    assert!(r.pass_keyboard_to_engine);
    assert_eq!(r.viewport_rect_px, Some([10.0, 40.0, 600.0, 500.0]));
    assert_eq!(r.viewport_size_px, (600, 500));

    // 2. Side-by-side Scene + Game tabs during Play Mode:
    //    Hovering Scene routes pointer rect to Scene View while keeping viewport_size_px anchored
    //    to the Game viewport so the running game does not resize.
    app.state.game_viewport_rect = Some(game_rect);
    let r_side_scene = app.compute_viewport_routing(1.0, (1440, 900));
    assert!(r_side_scene.scene_view_input);
    assert!(r_side_scene.pass_pointer_to_engine);
    assert_eq!(
        r_side_scene.viewport_rect_px,
        Some([10.0, 40.0, 600.0, 500.0])
    );
    assert_eq!(r_side_scene.viewport_size_px, (800, 450));

    // 3. Moving pointer to Game tab (no active Scene drag) routes back to Game View.
    app.state.scene_viewport_hovered = false;
    app.state.game_viewport_hovered = true;
    app.state.active_viewport_kind = ActiveViewportKind::Game;
    let r_side_game = app.compute_viewport_routing(1.0, (1440, 900));
    assert!(!r_side_game.scene_view_input);
    assert!(r_side_game.pass_pointer_to_engine);
    assert_eq!(
        r_side_game.viewport_rect_px,
        Some([620.0, 40.0, 800.0, 450.0])
    );
    assert_eq!(r_side_game.viewport_size_px, (800, 450));

    // 4. Active drag started in Scene View stays owned by Scene View even if pointer leaves rect.
    app.state.scene_viewport_hovered = false;
    app.state.game_viewport_hovered = false;
    app.state.active_viewport_kind = ActiveViewportKind::Scene;
    app.state.viewport_pointer_dragging = true;
    let r_drag = app.compute_viewport_routing(1.0, (1440, 900));
    assert!(r_drag.scene_view_input);
    assert!(r_drag.pass_pointer_to_engine);
    assert_eq!(r_drag.viewport_rect_px, Some([10.0, 40.0, 600.0, 500.0]));

    // 5. Control: active Game View drag crossing into a side-by-side Scene View MUST NOT be
    //    hijacked by Scene View mid-drag.
    app.state.active_viewport_kind = ActiveViewportKind::Game;
    app.state.viewport_pointer_dragging = true;
    app.state.scene_viewport_hovered = true;
    app.state.game_viewport_hovered = false;
    let r_game_drag_over_scene = app.compute_viewport_routing(1.0, (1440, 900));
    assert!(!r_game_drag_over_scene.scene_view_input);
    assert!(r_game_drag_over_scene.pass_pointer_to_engine);
    assert_eq!(
        r_game_drag_over_scene.viewport_rect_px,
        Some([620.0, 40.0, 800.0, 450.0])
    );

    // 6. Control: cursor_locked always yields to Game View.
    app.state.active_viewport_kind = ActiveViewportKind::Scene;
    app.state.cursor_locked = true;
    let r_locked = app.compute_viewport_routing(1.0, (1440, 900));
    assert!(!r_locked.scene_view_input);
    assert!(r_locked.pass_pointer_to_engine);
}

#[test]
fn play_mode_hovering_scene_view_dispatches_scene_shortcuts_even_when_game_was_focused() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared);
    let mut app = EditorApp::new(bridge, ThemePreset::Noir, Arc::new(AtomicBool::new(false)));
    app.layout.apply_preset(LayoutPreset::TwoByThree);
    app.state.status.is_playing = true;
    app.state.active_tool = crate::state::EditorTool::Move;

    let run_step = |app: &mut EditorApp, raw: egui::RawInput| {
        let mut out = app.ui_frame(raw);
        out.textures_delta.clear();
    };

    // Run one frame to populate live side-by-side Scene and Game viewport rects.
    run_step(&mut app, input(1));
    let scene_rect = app
        .state
        .scene_viewport_rect
        .expect("TwoByThree must show Scene tab");
    let game_rect = app
        .state
        .game_viewport_rect
        .expect("TwoByThree must show Game tab");

    // Hover Scene View while Game View still has focus (and active_viewport_kind = Game).
    let mut hover_scene = input(1);
    hover_scene
        .events
        .push(egui::Event::PointerMoved(scene_rect.center()));
    run_step(&mut app, hover_scene);
    app.state.game_viewport_focused = true;
    app.state.scene_viewport_focused = false;
    app.state.active_viewport_kind = ActiveViewportKind::Game;
    assert!(app.state.scene_viewport_hovered);

    // Press R (Scale tool) while still hovering Scene View -> must switch Scene tool to Scale!
    let mut key_r = input(1);
    key_r
        .events
        .push(egui::Event::PointerMoved(scene_rect.center()));
    key_r.events.push(egui::Event::Key {
        key: egui::Key::R,
        physical_key: Some(egui::Key::R),
        pressed: true,
        repeat: false,
        modifiers: egui::Modifiers::NONE,
    });
    run_step(&mut app, key_r);
    assert_eq!(
        app.state.active_tool,
        crate::state::EditorTool::Scale,
        "Hovering Scene View in Play Mode must allow Scene tool shortcuts (R -> Scale)"
    );

    // Control: hovering Game View during Play Mode suppresses Scene tool shortcuts (W stays Scale).
    let mut hover_game = input(1);
    hover_game
        .events
        .push(egui::Event::PointerMoved(game_rect.center()));
    run_step(&mut app, hover_game);
    assert!(app.state.game_viewport_hovered);
    let mut key_w = input(1);
    key_w
        .events
        .push(egui::Event::PointerMoved(game_rect.center()));
    key_w.events.push(egui::Event::Key {
        key: egui::Key::W,
        physical_key: Some(egui::Key::W),
        pressed: true,
        repeat: false,
        modifiers: egui::Modifiers::NONE,
    });
    run_step(&mut app, key_w);
    assert_eq!(
        app.state.active_tool,
        crate::state::EditorTool::Scale,
        "Hovering Game View in Play Mode must suppress Scene tool shortcuts so keys reach the game"
    );
}

#[test]
fn game_view_routing_respects_panel_size_fixed_presets_and_hidpi_scale() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared);
    let mut app = EditorApp::new(bridge, ThemePreset::Noir, Arc::new(AtomicBool::new(false)));

    let scene_rect = Rect::from_min_size(pos2(10.0, 40.0), vec2(900.0, 600.0));
    let game_rect = Rect::from_min_size(pos2(920.0, 40.0), vec2(640.0, 360.0));
    app.state.scene_viewport_rect = Some(scene_rect);
    app.state.game_viewport_rect = Some(game_rect);

    // 1. Edit mode with Game View active (Free Aspect) inside a larger outer Editor window:
    //    uses Game View panel dimensions (never the outer window size), scaling cleanly at 1x and 2x HiDPI.
    app.state.status.is_playing = false;
    app.state.active_viewport_kind = ActiveViewportKind::Game;
    app.state.game_aspect = crate::state::GameAspect::Free;
    assert_eq!(
        app.compute_viewport_routing(1.0, (1920, 1080))
            .viewport_size_px,
        (640, 360)
    );
    assert_eq!(
        app.compute_viewport_routing(2.0, (3840, 2160))
            .viewport_size_px,
        (1280, 720)
    );

    // 2. Fixed resolution presets (1280x720 / 1920x1080) keep exact pixel resolution independent
    //    of both outer Editor window size and 2x Retina/HiDPI scaleFactor (Edit and Play mode).
    app.state.game_aspect = crate::state::GameAspect::Hd1280x720;
    assert_eq!(
        app.compute_viewport_routing(1.0, (1920, 1080))
            .viewport_size_px,
        (1280, 720)
    );
    assert_eq!(
        app.compute_viewport_routing(2.0, (3840, 2160))
            .viewport_size_px,
        (1280, 720)
    );
    app.state.status.is_playing = true;
    app.state.game_aspect = crate::state::GameAspect::FullHd1920x1080;
    assert_eq!(
        app.compute_viewport_routing(2.0, (3840, 2160))
            .viewport_size_px,
        (1920, 1080)
    );

    // 3. Control: Scene View active in Edit mode still routes Scene View's own dimensions while
    //    poll_bridge syncs both gameViewportWidth/Height and sceneViewportWidth/Height once per resize.
    app.state.status.is_playing = false;
    app.state.active_viewport_kind = ActiveViewportKind::Scene;
    app.state.game_aspect = crate::state::GameAspect::Free;
    assert_eq!(
        app.compute_viewport_routing(1.0, (1920, 1080))
            .viewport_size_px,
        (900, 600)
    );
}

#[test]
fn prefab_stage_breadcrumb_bar_dirty_modal_ctrl_s_and_hierarchy_open_arrow() {
    let mut app = fixture();
    let run_step = |app: &mut EditorApp, raw: egui::RawInput| {
        let mut out = app.ui_frame(raw);
        out.textures_delta.clear();
    };
    // 1. Main Scene with a Prefab Instance root in Hierarchy -> clicking right-edge chevron opens InContext (mode=2).
    let mut inst = node("PlayerInstance", vec![]);
    inst.id = "101".into();
    inst.is_prefab_instance = true;
    inst.is_prefab_root = true;
    inst.prefab_asset_path = Some("Assets/Prefabs/Player.prefab".into());
    app.state.scenes = vec![SceneTree {
        name: "SampleScene".into(),
        path: "Assets/Scenes/SampleScene.unity".into(),
        is_active: true,
        is_loaded: true,
        is_dirty: false,
        roots: vec![inst],
        ..Default::default()
    }];
    app.bridge.shared().update_snapshot(|snap| {
        snap.phase = unbound_mcp::SessionPhase::Edit;
        snap.prefab_stage_asset_path = None;
    });
    app.sync_from_shared_and_bridge(false);
    let out = stable_frame(&mut app);
    while app.bridge.pop_native_command().is_some() {}

    let inst_clip = out
        .shapes
        .iter()
        .find_map(|cs| match &cs.shape {
            egui::Shape::Text(t) if t.galley.text() == "PlayerInstance" => Some(cs.clip_rect),
            _ => None,
        })
        .expect("PlayerInstance row should be painted");
    // Hierarchy clips the label right at `arrow_rect.left() - 4.0`; click center of the 16px arrow.
    interact_at(
        &mut app,
        pos2(inst_clip.right() + 12.0, inst_clip.center().y),
    );
    let mut cmds = Vec::new();
    while let Some(c) = app.bridge.pop_native_command() {
        cmds.push(c.command);
    }
    assert!(
        cmds.iter().any(|c| matches!(
            c,
            NativeGuiCommand::PrefabEditOpen {
                asset_path,
                opened_from_instance_id: Some(id),
                mode: 2,
                save_current_before_open: false,
            } if asset_path == "Assets/Prefabs/Player.prefab" && id == "101"
        )),
        "expected '>' button to emit PrefabEditOpen InContext for instance 101, got {cmds:?}"
    );

    // 2. Ctrl+S outside Prefab Stage saves the Scene (SceneSaveAll).
    let mut ctrl_s = input(1);
    ctrl_s.events.push(egui::Event::Key {
        key: egui::Key::S,
        physical_key: Some(egui::Key::S),
        pressed: true,
        repeat: false,
        modifiers: egui::Modifiers::COMMAND,
    });
    run_step(&mut app, ctrl_s.clone());
    // Release Key::S so egui does not mark the next Ctrl+S press as a key repeat.
    let mut ctrl_s_up = input(1);
    ctrl_s_up.events.push(egui::Event::Key {
        key: egui::Key::S,
        physical_key: Some(egui::Key::S),
        pressed: false,
        repeat: false,
        modifiers: egui::Modifiers::NONE,
    });
    run_step(&mut app, ctrl_s_up);
    let mut cmds = Vec::new();
    while let Some(c) = app.bridge.pop_native_command() {
        cmds.push(c.command);
    }
    assert!(
        cmds.contains(&NativeGuiCommand::SceneSaveAll),
        "Ctrl+S outside Prefab Stage should emit SceneSaveAll, got {cmds:?}"
    );

    // 3. Enter dirty Prefab Stage (InContext, Auto Save OFF) with breadcrumbs.
    app.bridge.shared().update_snapshot(|snap| {
        snap.prefab_stage_asset_path = Some("Assets/Prefabs/Player.prefab".into());
        snap.prefab_stage_read_only = false;
        snap.prefab_stage_dirty = true;
        snap.prefab_stage_in_context = true;
        snap.prefab_stage_auto_save = false;
        snap.prefab_stage_context_mode = 1; // Gray
        snap.stage_breadcrumbs = vec![
            unbound_mcp::StageBreadcrumb {
                name: "SampleScene".into(),
                asset_path: "Assets/Scenes/SampleScene.unity".into(),
                is_prefab: false,
                is_read_only: false,
                is_in_context: false,
                is_dirty: false,
            },
            unbound_mcp::StageBreadcrumb {
                name: "Player".into(),
                asset_path: "Assets/Prefabs/Player.prefab".into(),
                is_prefab: true,
                is_read_only: false,
                is_in_context: true,
                is_dirty: true,
            },
        ];
    });
    app.sync_from_shared_and_bridge(false);
    let out = stable_frame(&mut app);
    while app.bridge.pop_native_command().is_some() {}

    // Breadcrumb bar renders Scene name, Prefab name*, Auto Save, Save, and Context dropdown.
    let _ = label_rect(&out, "SampleScene");
    let _ = label_rect(&out, "Player*");
    let _ = label_rect(&out, "Auto Save");
    let _ = label_rect(&out, "Context: Gray");

    // Ctrl+S inside Prefab Stage emits PrefabEditSave (NOT SceneSaveAll).
    run_step(&mut app, ctrl_s);
    let mut cmds = Vec::new();
    while let Some(c) = app.bridge.pop_native_command() {
        cmds.push(c.command);
    }
    assert!(
        cmds.contains(&NativeGuiCommand::PrefabEditSave)
            && !cmds.contains(&NativeGuiCommand::SceneSaveAll),
        "Ctrl+S inside Prefab Stage must emit PrefabEditSave only, got {cmds:?}"
    );

    // Clicking SampleScene breadcrumb while dirty + Auto Save OFF opens confirmation modal instead of closing immediately.
    let scene_crumb = label_rect(&out, "SampleScene");
    interact_at(&mut app, scene_crumb.center());
    assert!(
        app.state.pending_prefab_stage_exit.is_some(),
        "dirty Prefab Stage with Auto Save OFF should open confirmation modal"
    );
    let modal_out = stable_frame(&mut app);
    let dont_save = label_rect(&modal_out, "Don't Save");
    while app.bridge.pop_native_command().is_some() {}
    interact_at(&mut app, dont_save.center());
    let mut cmds = Vec::new();
    while let Some(c) = app.bridge.pop_native_command() {
        cmds.push(c.command);
    }
    assert!(
        cmds.contains(&NativeGuiCommand::StageNavigateTo {
            index: 0,
            save_before_exit: false,
        }),
        "Don't Save should navigate directly to breadcrumb 0 without saving, got {cmds:?}"
    );
    assert!(app.state.pending_prefab_stage_exit.is_none());

    // Clicking SampleScene breadcrumb -> Save emits a single atomic StageNavigateTo(save_before_exit: true).
    interact_at(&mut app, scene_crumb.center());
    assert!(app.state.pending_prefab_stage_exit.is_some());
    let modal_out = stable_frame(&mut app);
    // Pick the modal's "Save" button (centered near the window middle, below y=250).
    let modal_save = modal_out
        .shapes
        .iter()
        .find_map(|cs| match &cs.shape {
            egui::Shape::Text(t) if t.galley.text() == "Save" && t.pos.y > 250.0 => {
                Some(Rect::from_min_size(t.pos, t.galley.size()))
            }
            _ => None,
        })
        .expect("modal Save button");
    while app.bridge.pop_native_command().is_some() {}
    interact_at(&mut app, modal_save.center());
    let mut cmds = Vec::new();
    while let Some(c) = app.bridge.pop_native_command() {
        cmds.push(c.command);
    }
    assert_eq!(
        cmds,
        vec![NativeGuiCommand::StageNavigateTo {
            index: 0,
            save_before_exit: true,
        }],
        "modal Save must emit a single atomic save-then-navigate command"
    );

    // Entering Play while dirty + Auto Save OFF must also open the confirmation modal.
    crate::app::request_prefab_stage_exit(
        &mut app.state,
        &app.bridge,
        crate::state::PrefabStageExitAction::PlayEnter,
    );
    assert_eq!(
        app.state.pending_prefab_stage_exit,
        Some(crate::state::PrefabStageExitAction::PlayEnter)
    );
    let modal_out = stable_frame(&mut app);
    let modal_save = modal_out
        .shapes
        .iter()
        .find_map(|cs| match &cs.shape {
            egui::Shape::Text(t) if t.galley.text() == "Save" && t.pos.y > 250.0 => {
                Some(Rect::from_min_size(t.pos, t.galley.size()))
            }
            _ => None,
        })
        .expect("Play modal Save button");
    while app.bridge.pop_native_command().is_some() {}
    interact_at(&mut app, modal_save.center());
    let mut cmds = Vec::new();
    while let Some(c) = app.bridge.pop_native_command() {
        cmds.push(c.command);
    }
    assert_eq!(
        cmds,
        vec![NativeGuiCommand::PlayEnter {
            save_prefab_before_play: true,
        }],
        "Play modal Save must emit atomic PlayEnter(save_prefab_before_play: true)"
    );
}

#[test]
fn prefab_stage_in_context_and_overrides_visual_proof() {
    // 1. In-Context Prefab Stage workspace with blue breadcrumb bar, Context: Gray, and isolated Hierarchy.
    let mut app = fixture();
    app.bridge.shared().update_snapshot(|snap| {
        snap.phase = unbound_mcp::SessionPhase::Edit;
        snap.prefab_stage_asset_path = Some("Assets/Prefabs/HeroTotem.prefab".into());
        snap.prefab_stage_read_only = false;
        snap.prefab_stage_dirty = true;
        snap.prefab_stage_in_context = true;
        snap.prefab_stage_auto_save = false;
        snap.prefab_stage_context_mode = 1; // Gray
        snap.stage_breadcrumbs = vec![
            unbound_mcp::StageBreadcrumb {
                name: "MainProofScene".into(),
                asset_path: "Assets/Scenes/MainProofScene.unity".into(),
                is_prefab: false,
                is_read_only: false,
                is_in_context: false,
                is_dirty: false,
            },
            unbound_mcp::StageBreadcrumb {
                name: "HeroTotem".into(),
                asset_path: "Assets/Prefabs/HeroTotem.prefab".into(),
                is_prefab: true,
                is_read_only: false,
                is_in_context: true,
                is_dirty: true,
            },
        ];
        snap.selected_ids = vec!["HeroTotem".into()];
        snap.active_selection_id = Some("HeroTotem".into());
    });
    app.sync_from_shared_and_bridge(false);
    let mut totem = node(
        "HeroTotem",
        vec![node("TotemCrown", vec![]), node("AddedCyanWing", vec![])],
    );
    totem.id = "HeroTotem".into();
    app.state.scenes = vec![SceneTree {
        name: "HeroTotem.prefab".into(),
        path: "Assets/Prefabs/HeroTotem.prefab".into(),
        is_active: true,
        is_loaded: true,
        is_dirty: true,
        roots: vec![totem],
        ..Default::default()
    }];
    app.state.hierarchy_expanded = ["HeroTotem"].map(String::from).into();
    if let Some(scene_path) = std::env::var_os("UNBOUND_UI_SCENE_PREFAB") {
        let pixels = image::open(scene_path).unwrap().into_rgba8();
        let img = ColorImage::from_rgba_unmultiplied(
            [pixels.width() as usize, pixels.height() as usize],
            pixels.as_raw(),
        );
        let tex = app
            .ctx
            .load_texture("scene_prefab", img, TextureOptions::LINEAR);
        app.state.scene_viewport_texture_id = Some(tex.id());
        let mut out = frame(&mut app, 2);
        for _ in 0..2 {
            out.append(frame(&mut app, 2));
        }
        let _ = label_rect(&out, "MainProofScene");
        let _ = label_rect(&out, "HeroTotem*");
        let _ = label_rect(&out, "Context: Gray");
        if let Some(cap) = std::env::var_os("UNBOUND_UI_CAPTURE_PREFAB") {
            let cap_path = std::path::PathBuf::from(cap);
            let _ = std::fs::create_dir_all(cap_path.parent().unwrap());
            capture(&mut app, out, 2688, 1680, &cap_path);
        }
        drop(tex);
    } else {
        let out = stable_frame(&mut app);
        let _ = label_rect(&out, "MainProofScene");
        let _ = label_rect(&out, "HeroTotem*");
        let _ = label_rect(&out, "Context: Gray");
    }

    // 2. Main Scene Inspector with Prefab Overrides diff popup open (Apply All / Revert All).
    let mut ov_app = fixture();
    let mut inst = node("HeroTotem", vec![node("TotemCrown", vec![])]);
    inst.id = "HeroTotem".into();
    inst.is_prefab_instance = true;
    inst.is_prefab_root = true;
    inst.has_prefab_overrides = true;
    inst.prefab_asset_path = Some("Assets/Prefabs/HeroTotem.prefab".into());
    ov_app.state.scenes = vec![SceneTree {
        name: "MainProofScene".into(),
        path: "Assets/Scenes/MainProofScene.unity".into(),
        is_active: true,
        is_loaded: true,
        is_dirty: false,
        roots: vec![inst],
        ..Default::default()
    }];
    ov_app.state.active_selection_id = Some("HeroTotem".into());
    ov_app.state.selected_ids = vec!["HeroTotem".into()];
    ov_app.state.prefab_overrides_popup_open = true;
    ov_app.state.inspected_prefab_overrides = Some(crate::state::PrefabOverridesData {
        go_id: "HeroTotem".into(),
        prefab_asset_path: "Assets/Prefabs/HeroTotem.prefab".into(),
        total_count: 3,
        entries: vec![
            crate::state::PrefabOverrideEntry {
                target_id: "100".into(),
                target_name: "Transform".into(),
                property_path: "m_LocalScale.x".into(),
                asset_value: "1.1".into(),
                value: "2.25".into(),
                kind: "Property".into(),
            },
            crate::state::PrefabOverrideEntry {
                target_id: "101".into(),
                target_name: "MeshRenderer".into(),
                property_path: "m_CastShadows".into(),
                asset_value: "On".into(),
                value: "Off".into(),
                kind: "Property".into(),
            },
            crate::state::PrefabOverrideEntry {
                target_id: "102".into(),
                target_name: "MeshRenderer".into(),
                property_path: "m_Materials.Array.data[0]".into(),
                asset_value: "Orange".into(),
                value: "Cyan".into(),
                kind: "Property".into(),
            },
        ],
        overridden_paths: [
            "m_LocalScale.x",
            "m_CastShadows",
            "m_Materials.Array.data[0]",
        ]
        .map(String::from)
        .into(),
    });
    if let Some(scene_path) = std::env::var_os("UNBOUND_UI_SCENE_OVERRIDES") {
        let pixels = image::open(scene_path).unwrap().into_rgba8();
        let img = ColorImage::from_rgba_unmultiplied(
            [pixels.width() as usize, pixels.height() as usize],
            pixels.as_raw(),
        );
        let tex = ov_app
            .ctx
            .load_texture("scene_overrides", img, TextureOptions::LINEAR);
        ov_app.state.scene_viewport_texture_id = Some(tex.id());
        let mut out = frame(&mut ov_app, 2);
        for _ in 0..2 {
            out.append(frame(&mut ov_app, 2));
        }
        let _ = label_rect(&out, "Prefab Overrides");
        let _ = label_rect(&out, "Apply All");
        let _ = label_rect(&out, "Revert All");
        if let Some(cap) = std::env::var_os("UNBOUND_UI_CAPTURE_OVERRIDES") {
            let cap_path = std::path::PathBuf::from(cap);
            let _ = std::fs::create_dir_all(cap_path.parent().unwrap());
            capture(&mut ov_app, out, 2688, 1680, &cap_path);
        }
        drop(tex);
    } else {
        let out = stable_frame(&mut ov_app);
        let _ = label_rect(&out, "Prefab Overrides");
        let _ = label_rect(&out, "Apply All");
        let _ = label_rect(&out, "Revert All");
    }
}

#[test]
fn prefab_stage_dirty_ancestor_prompts_on_breadcrumb_jump_even_when_top_stage_clean() {
    let mut app = fixture();
    app.bridge.shared().update_snapshot(|snap| {
        snap.phase = unbound_mcp::SessionPhase::Edit;
        snap.prefab_stage_asset_path = Some("Assets/Prefabs/NestedChild.prefab".into());
        snap.prefab_stage_read_only = false;
        snap.prefab_stage_dirty = false; // top child stage is clean!
        snap.prefab_stage_in_context = true;
        snap.prefab_stage_auto_save = false;
        snap.prefab_stage_context_mode = 1;
        snap.stage_breadcrumbs = vec![
            unbound_mcp::StageBreadcrumb {
                name: "SampleScene".into(),
                asset_path: "Assets/Scenes/SampleScene.unity".into(),
                is_prefab: false,
                is_read_only: false,
                is_in_context: false,
                is_dirty: false,
            },
            unbound_mcp::StageBreadcrumb {
                name: "ParentPrefab".into(),
                asset_path: "Assets/Prefabs/ParentPrefab.prefab".into(),
                is_prefab: true,
                is_read_only: false,
                is_in_context: true,
                is_dirty: true, // dirty ancestor!
            },
            unbound_mcp::StageBreadcrumb {
                name: "NestedChild".into(),
                asset_path: "Assets/Prefabs/NestedChild.prefab".into(),
                is_prefab: true,
                is_read_only: false,
                is_in_context: true,
                is_dirty: false,
            },
        ];
    });
    app.sync_from_shared_and_bridge(false);
    let out = stable_frame(&mut app);
    while app.bridge.pop_native_command().is_some() {}

    // Jumping back to MainScene (index 0) pops dirty ParentPrefab -> must open confirmation modal!
    let scene_crumb = label_rect(&out, "SampleScene");
    interact_at(&mut app, scene_crumb.center());
    assert_eq!(
        app.state.pending_prefab_stage_exit,
        Some(PrefabStageExitAction::NavigateTo(0))
    );
    let modal_out = stable_frame(&mut app);
    let save_btn = modal_out
        .shapes
        .iter()
        .rev()
        .find_map(|s| match &s.shape {
            egui::Shape::Text(t) if t.galley.text() == "Save" && t.pos.y > 200. => {
                Some(Rect::from_min_size(t.pos, t.galley.size()))
            }
            _ => None,
        })
        .expect("modal Save button");
    while app.bridge.pop_native_command().is_some() {}
    interact_at(&mut app, save_btn.center());
    let mut cmds = Vec::new();
    while let Some(c) = app.bridge.pop_native_command() {
        cmds.push(c.command);
    }
    assert!(
        cmds.contains(&NativeGuiCommand::StageNavigateTo {
            index: 0,
            save_before_exit: true,
        }),
        "Modal Save must emit atomic StageNavigateTo(0, save_before_exit: true), got {cmds:?}"
    );
    assert!(app.state.pending_prefab_stage_exit.is_none());
}

#[test]
fn zero_json_static_guard_for_scene_view_and_chrome() {
    let sources = [
        ("panels/viewport.rs", include_str!("panels/viewport.rs")),
        (
            "panels/gizmo_overlay.rs",
            include_str!("panels/gizmo_overlay.rs"),
        ),
        ("panels/chrome.rs", include_str!("panels/chrome.rs")),
        ("panels/console.rs", include_str!("panels/console.rs")),
        ("panels/hierarchy.rs", include_str!("panels/hierarchy.rs")),
        ("panels/project.rs", include_str!("panels/project.rs")),
        ("shortcuts.rs", include_str!("shortcuts.rs")),
        ("thumbnails.rs", include_str!("thumbnails.rs")),
        ("app.rs", include_str!("app.rs")),
    ];
    for (name, src) in sources {
        assert!(
            !src.contains("serde_json::json!") && !src.contains("json!("),
            "{name} must NOT contain serde_json::json! or json!( (Zero-JSON Editor GUI boundary)"
        );
    }
}

#[test]
fn scene_overlays_marquee_and_custom_game_presets() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared.clone());
    let mut app = EditorApp::new(
        bridge.clone(),
        ThemePreset::Noir,
        Arc::new(AtomicBool::new(false)),
    );

    // Custom Game View presets (fixed resolution and aspect ratio) + Maximize on Play.
    let idx_res = app
        .state
        .add_custom_game_preset("4K UHD".into(), true, 3840, 2160);
    assert_eq!(app.state.game_selected_custom_preset, Some(idx_res));
    assert_eq!(app.state.active_game_aspect_label(), "4K UHD");
    assert_eq!(app.state.active_game_fixed_resolution(), Some((3840, 2160)));
    assert!((app.state.active_game_aspect_ratio().unwrap() - (16.0 / 9.0)).abs() < 1e-4);

    let idx_ratio = app
        .state
        .add_custom_game_preset(String::new(), false, 21, 9);
    assert_eq!(app.state.game_selected_custom_preset, Some(idx_ratio));
    assert_eq!(app.state.active_game_aspect_label(), "21:9");
    assert_eq!(app.state.active_game_fixed_resolution(), None);
    assert!((app.state.active_game_aspect_ratio().unwrap() - (21.0 / 9.0)).abs() < 1e-4);

    // Scene View Overlays (dock edges, collapse, visibility toggle) + live marquee rect render cleanly.
    app.state.scene_marquee_rect = Some([0.2, 0.2, 0.7, 0.75]);
    app.state.scene_overlays.visible = true;
    app.state.scene_overlays.tools_open = true;
    app.state.scene_overlays.tools_collapsed = false;
    app.state.scene_overlays.grid_open = true;
    app.state.scene_overlays.grid_collapsed = false;
    app.state.scene_overlays.orientation_open = true;

    for dock in [
        crate::state::OverlayDockEdge::Left,
        crate::state::OverlayDockEdge::Top,
        crate::state::OverlayDockEdge::Right,
    ] {
        app.state.scene_overlays.tools_dock = dock;
        let _ = stable_frame(&mut app);
    }

    // Maximize on Play maximizes Game View on Play entry and restores on Stop.
    app.state.game_play_mode = crate::state::GamePlayFocusMode::PlayMaximized;
    shared.update_snapshot(|snap| {
        snap.is_playing = true;
        snap.is_paused = false;
    });
    app.sync_from_shared_and_bridge(false);
    assert!(app.maximized_for_play);

    shared.update_snapshot(|snap| {
        snap.is_playing = false;
        snap.is_paused = false;
    });
    app.sync_from_shared_and_bridge(false);
    assert!(!app.maximized_for_play);
}

#[test]
fn e015_error_pause_shortcuts_dynamic_menu_and_status_progress() {
    let shared = Arc::new(unbound_mcp::SharedState::new());
    let bridge = EditorBridge::new(shared.clone());
    let mut app = EditorApp::new(
        bridge.clone(),
        ThemePreset::Noir,
        Arc::new(AtomicBool::new(false)),
    );

    // Seed Hierarchy & selection
    let go_a = crate::state::GameObjectNode {
        id: "go:1:10".into(),
        instance_id: 10,
        name: "Player".into(),
        path: "Player".into(),
        active_self: true,
        active_in_hierarchy: true,
        ..Default::default()
    };
    let go_b = crate::state::GameObjectNode {
        id: "go:1:20".into(),
        instance_id: 20,
        name: "Enemy".into(),
        path: "Enemy".into(),
        active_self: true,
        active_in_hierarchy: true,
        ..Default::default()
    };
    app.state.scenes = vec![crate::state::SceneTree {
        name: "Sample".into(),
        path: "Assets/Scenes/Sample.unity".into(),
        is_loaded: true,
        is_active: true,
        roots: vec![go_a, go_b],
        ..Default::default()
    }];
    app.state.active_selection_id = Some("go:1:10".into());
    app.state.selected_ids = vec!["go:1:10".into()];
    app.state.scene_cam_pos = [1.0, 2.0, 3.0];
    app.state.scene_cam_euler = [10.0, 20.0, 30.0];
    app.state.scene_cam_pivot = [4.0, 5.0, 6.0];
    app.state.dynamic_menus = vec![DynamicMenuItem {
        path: "Tools/Run Check".into(),
        display_label: "Run Check".into(),
        priority: 10,
        enabled: true,
        checked: false,
        is_builtin: false,
        shortcut_modifiers: unbound_runtime::editor_gui_ffi::MENU_MOD_COMMAND
            | unbound_runtime::editor_gui_ffi::MENU_MOD_SHIFT,
        shortcut_key: 11,
        shortcut_display: shortcuts::format_menu_shortcut_chord(
            unbound_runtime::editor_gui_ffi::MENU_MOD_COMMAND
                | unbound_runtime::editor_gui_ffi::MENU_MOD_SHIFT,
            11,
        ),
    }];

    let drain_cmds = |b: &EditorBridge| -> Vec<NativeGuiCommand> {
        let mut out = Vec::new();
        while let Some(q) = b.pop_native_command() {
            out.push(q.command);
        }
        out
    };

    // 1. Error Pause: Log/Warning must NOT pause; Error/Exception MUST dispatch PlayPause.
    app.state.console_error_pause = true;
    shared.update_snapshot(|snap| {
        snap.is_playing = true;
        snap.is_paused = false;
    });
    app.sync_shared_and_responses(false);
    let _ = drain_cmds(&bridge);

    shared.push_log_level(unbound_mcp::ConsoleLevel::Log, "Info line");
    shared.push_log_level(unbound_mcp::ConsoleLevel::Warning, "Warn line");
    app.sync_shared_and_responses(false);
    assert!(
        drain_cmds(&bridge).is_empty(),
        "Log and Warning must NOT trigger Error Pause"
    );

    shared.push_log_level(unbound_mcp::ConsoleLevel::Error, "NullReferenceException");
    app.sync_shared_and_responses(false);
    let pause_cmds = drain_cmds(&bridge);
    assert!(
        pause_cmds.contains(&NativeGuiCommand::PlayPause),
        "Error during Play Mode with Error Pause ON must emit PlayPause, got {pause_cmds:?}"
    );

    // Return to Edit Mode for authoring shortcuts (preserve active selection in snapshot)
    shared.update_snapshot(|snap| {
        snap.is_playing = false;
        snap.is_paused = false;
        snap.selected_ids = vec!["go:1:10".into()];
        snap.active_selection_id = Some("go:1:10".into());
    });
    app.sync_shared_and_responses(false);
    let _ = drain_cmds(&bridge);

    // 2. Execute E015 shortcuts and verify typed Zero-JSON commands
    app.execute_shortcuts(
        &[
            ShortcutAction::Toggle2DMode,
            ShortcutAction::AlignWithView,
            ShortcutAction::MoveToView,
            ShortcutAction::ToggleGridSnapping,
            ShortcutAction::IncreaseGridSize,
            ShortcutAction::DecreaseGridSize,
            ShortcutAction::PushGridToSelected,
            ShortcutAction::ResetGrid,
            ShortcutAction::ToggleActiveSelf,
            ShortcutAction::CreateEmptyChild,
            ShortcutAction::ToggleVisibilitySelected,
            ShortcutAction::TogglePickingSelected,
            ShortcutAction::RefreshAssets,
            ShortcutAction::SelectAll,
            ShortcutAction::ExecuteDynamicMenu(0),
            ShortcutAction::FocusConsole,
        ],
        false,
    );
    let cmds = drain_cmds(&bridge);
    assert!(cmds.iter().any(|c| matches!(
        c,
        NativeGuiCommand::TransformSet {
            position: Some([1.0, 2.0, 3.0]),
            euler_angles: Some([10.0, 20.0, 30.0]),
            ..
        }
    )));
    assert!(cmds.iter().any(|c| matches!(
        c,
        NativeGuiCommand::TransformSet {
            position: Some([4.0, 5.0, 6.0]),
            euler_angles: None,
            ..
        }
    )));
    assert!(cmds.iter().any(|c| matches!(
        c,
        NativeGuiCommand::MultiGameObjectModify {
            active: Some(false),
            ..
        }
    )));
    assert!(
        cmds.iter()
            .any(|c| matches!(c, NativeGuiCommand::SceneVisibilitySet { action: 2, .. }))
    );
    assert!(
        cmds.iter()
            .any(|c| matches!(c, NativeGuiCommand::ScenePickingSet { action: 2, .. }))
    );
    assert!(
        cmds.iter()
            .any(|c| matches!(c, NativeGuiCommand::AssetRefresh))
    );
    assert!(cmds.iter().any(|c| matches!(
        c,
        NativeGuiCommand::MenuExecute { path } if path == "Tools/Run Check"
    )));
    assert!(app.layout.is_tab_visible(&EditorTab::Console));

    // Deselect All clears selection
    app.execute_shortcuts(&[ShortcutAction::DeselectAll], false);
    assert!(app.state.selected_ids.is_empty());
    assert!(app.state.active_selection_id.is_none());

    // Escape exits Prefab Stage when active and no modals were open, but must NOT exit
    // Prefab Stage on the same keypress that dismissed an overlay/modal.
    shared.update_snapshot(|snap| {
        snap.prefab_stage_asset_path = Some("Assets/Prefabs/Hero.prefab".into());
        snap.prefab_stage_dirty = false;
    });
    app.sync_shared_and_responses(false);
    let _ = drain_cmds(&bridge);
    app.execute_shortcuts(&[ShortcutAction::ExitPrefabStage], true);
    assert!(
        drain_cmds(&bridge).is_empty(),
        "Escape that closed a modal/drag must not also exit Prefab Stage"
    );
    app.execute_shortcuts(&[ShortcutAction::ExitPrefabStage], false);
    let exit_cmds = drain_cmds(&bridge);
    assert!(
        exit_cmds.contains(&NativeGuiCommand::PrefabEditClose {
            save_before_exit: false
        }),
        "Escape in clean Prefab Stage must emit PrefabEditClose, got {exit_cmds:?}"
    );

    // 3. Status Bar live background progress reflects PrewarmProgressHandle
    let prewarm = unbound_runtime::prewarm::PrewarmProgress::new();
    prewarm.phase.store(
        unbound_runtime::prewarm::PrewarmPhase::TexturesAndAtlases as u8,
        std::sync::atomic::Ordering::Release,
    );
    prewarm
        .total
        .store(100, std::sync::atomic::Ordering::Release);
    prewarm
        .completed
        .store(42, std::sync::atomic::Ordering::Release);
    if let Ok(mut cur) = prewarm.current_asset.lock() {
        *cur = "Assets/Textures/Hero.png".into();
    }
    app.set_prewarm_progress(Some(prewarm));
    app.sync_shared_and_responses(false);
    assert!(app.state.status_bg_progress.active);
    assert!(app.state.status_bg_progress.determinate);
    assert_eq!(app.state.status_bg_progress.task_label, "Importing 42/100");
    assert_eq!(
        app.state.status_bg_progress.detail_label,
        "Assets/Textures/Hero.png"
    );

    // Render cleanly across presets with live Status Bar progress
    app.layout
        .apply_preset(crate::layout::LayoutPreset::TwoByThree);
    let _ = stable_frame(&mut app);
    app.layout.apply_preset(crate::layout::LayoutPreset::Tall);
    let _ = stable_frame(&mut app);
}

fn secondary_input(sec_id: u64, width: f32, height: f32, scale: u32) -> RawInput {
    let vp_id = EditorApp::secondary_viewport_id(sec_id);
    let mut raw = RawInput {
        viewport_id: vp_id,
        screen_rect: Some(Rect::from_min_size(pos2(0., 0.), vec2(width, height))),
        time: Some(1.),
        ..Default::default()
    };
    raw.viewports.insert(
        vp_id,
        egui::ViewportInfo {
            parent: Some(egui::ViewportId::ROOT),
            native_pixels_per_point: Some(scale as f32),
            ..Default::default()
        },
    );
    raw
}

fn collect_shape_texts(output: &egui::FullOutput) -> Vec<String> {
    output
        .shapes
        .iter()
        .filter_map(|s| match &s.shape {
            egui::Shape::Text(t) => Some(t.galley.text().to_string()),
            _ => None,
        })
        .collect()
}

#[test]
fn multi_window_pop_out_renders_secondary_os_windows_routes_input_and_docks_back() {
    use unbound_app::overlay::{
        EditorOverlay, MonitorWorkArea, SecondaryWindowCommand, SecondaryWindowId,
    };

    let mut app = fixture();
    app.state.scenes[0].path = "Assets/Scenes/DemoScene.unity".into();
    let bridge = app.bridge.clone();
    // Provide a single 1920x1080 monitor so saved off-screen Monitor-2 coordinates get clamped.
    app.update_monitors(&[MonitorWorkArea {
        name: Some("DP-1".into()),
        position_px: (0, 0),
        size_px: (1920, 1080),
        scale_factor_millis: 1000,
    }]);

    // Pop out Game (on a disconnected second monitor) and Inspector simultaneously.
    let offscreen_bounds = crate::layout::SecondaryWindowBounds {
        x: Some(2500),
        y: Some(120),
        width: 1000,
        height: 700,
        maximized: false,
        monitor_name: Some("DP-2".into()),
    };
    let game_id = app
        .layout
        .pop_out_tab(&EditorTab::Game, Some(offscreen_bounds))
        .expect("pop out Game");
    let insp_id = app
        .layout
        .pop_out_tab(&EditorTab::Inspector, None)
        .expect("pop out Inspector");

    // Reconciler must emit Open for both windows, clamping Game onto DP-1.
    let mut cmds = Vec::new();
    app.drain_window_commands(&mut cmds);
    assert_eq!(cmds.len(), 2);
    match &cmds[0] {
        SecondaryWindowCommand::Open(spec) => {
            assert_eq!(spec.id, SecondaryWindowId(game_id));
            assert_eq!(spec.title, "Game — Unbound Editor");
            let (x, y) = spec.outer_position_px.expect("clamped position");
            assert!((0..1920).contains(&x), "x={x} should be clamped onto DP-1");
            assert!((0..1080).contains(&y), "y={y} should be clamped onto DP-1");
        }
        other => panic!("expected Open for Game, got {other:?}"),
    }
    match &cmds[1] {
        SecondaryWindowCommand::Open(spec) => {
            assert_eq!(spec.id, SecondaryWindowId(insp_id));
            assert_eq!(spec.title, "Inspector — Unbound Editor");
        }
        other => panic!("expected Open for Inspector, got {other:?}"),
    }

    // Second drain while pending opens are in flight must emit nothing (no duplicate OS windows).
    cmds.clear();
    app.drain_window_commands(&mut cmds);
    assert!(cmds.is_empty());

    // Render main window at 1x and both popped-out secondary OS windows (Game at 2x HiDPI!).
    let mut main_out = frame(&mut app, 1);
    main_out.textures_delta.clear();
    let mut game_out = app
        .secondary_ui_frame(game_id, secondary_input(game_id, 800., 600., 2))
        .expect("Game secondary frame");
    game_out.textures_delta.clear();
    let mut insp_out = app
        .secondary_ui_frame(insp_id, secondary_input(insp_id, 420., 760., 1))
        .expect("Inspector secondary frame");
    insp_out.textures_delta.clear();

    let main_texts = collect_shape_texts(&main_out);
    let game_texts = collect_shape_texts(&game_out);
    let insp_texts = collect_shape_texts(&insp_out);

    assert!(main_texts.iter().any(|t| t == "Scene"));
    assert!(main_texts.iter().any(|t| t == "Hierarchy"));
    assert!(!main_texts.iter().any(|t| t == "CapsuleCollider"));
    assert!(
        game_texts.iter().any(|t| t == "Game"),
        "popped-out Game window should render Game tab header: {game_texts:?}"
    );
    assert!(
        insp_texts.iter().any(|t| t == "Is Trigger"),
        "popped-out Inspector window should render selected component fields"
    );

    // Viewport ownership & mixed-DPI routing: Scene belongs to main (1x), Game to secondary (2x).
    assert_eq!(app.scene_viewport_window, None);
    assert_eq!(app.game_viewport_window, Some(game_id));
    assert!((app.game_viewport_ppp - 2.0).abs() < 0.01);

    app.state.status.is_playing = true;
    app.state.game_viewport_focused = true;
    app.state.scene_viewport_focused = false;
    let play_routing = app.compute_viewport_routing(1.0, (1344, 840));
    assert_eq!(
        play_routing.viewport_window,
        Some(SecondaryWindowId(game_id)),
        "Play Mode routing must target the secondary OS window hosting Game"
    );
    assert!(
        play_routing.viewport_size_px.0 > 1200,
        "2x HiDPI secondary Game window should compute physical 2x viewport size, got {:?}",
        play_routing.viewport_size_px
    );
    app.state.status.is_playing = false;

    // Keyboard shortcuts (e.g., Ctrl+S Save and E Rotate tool) work when a secondary window has focus!
    let mut shortcut_raw = secondary_input(insp_id, 420., 760., 1);
    let mods = egui::Modifiers {
        ctrl: true,
        command: true,
        ..Default::default()
    };
    shortcut_raw.events.push(egui::Event::Key {
        key: egui::Key::S,
        physical_key: Some(egui::Key::S),
        pressed: true,
        repeat: false,
        modifiers: mods,
    });
    shortcut_raw.events.push(egui::Event::Key {
        key: egui::Key::E,
        physical_key: Some(egui::Key::E),
        pressed: true,
        repeat: false,
        modifiers: egui::Modifiers::NONE,
    });
    let mut shortcut_out = app
        .secondary_ui_frame(insp_id, shortcut_raw)
        .expect("shortcut secondary frame");
    shortcut_out.textures_delta.clear();
    let mut saw_save = false;
    while let Some(cmd) = bridge.pop_native_command() {
        if matches!(
            cmd.command,
            NativeGuiCommand::SceneSaveAll | NativeGuiCommand::SceneSave { .. }
        ) {
            saw_save = true;
        }
    }
    assert!(
        saw_save,
        "Ctrl+S pressed while secondary Inspector window is focused must save the scene"
    );
    assert_eq!(
        app.state.active_tool,
        EditorTool::Rotate,
        "E pressed while secondary window is focused must switch to Rotate tool"
    );

    // Dock Game back to main window -> reconciler emits Close for game_id and Game renders in main.
    assert!(app.layout.dock_back_tab(game_id, &EditorTab::Game));
    cmds.clear();
    app.drain_window_commands(&mut cmds);
    assert!(
        cmds.contains(&SecondaryWindowCommand::Close(SecondaryWindowId(game_id))),
        "docking back sole tab must close its secondary OS window, got {cmds:?}"
    );
    assert_eq!(app.layout.find_tab_window(&EditorTab::Game), Some(None));
    let mut docked_out = frame(&mut app, 1);
    docked_out.textures_delta.clear();
    assert_eq!(app.game_viewport_window, None);
}

#[test]
fn secondary_close_docks_core_tabs_and_main_close_respects_unsaved_changes() {
    use unbound_app::overlay::{EditorOverlay, SecondaryWindowId};

    let mut app = fixture();
    app.state.scenes[0].path = "Assets/Scenes/DemoScene.unity".into();
    let bridge = app.bridge.clone();

    // Pop out Inspector (core) + add Profiler (utility) to the same secondary OS window.
    let insp_win = app
        .layout
        .pop_out_tab(&EditorTab::Inspector, None)
        .expect("pop out Inspector");
    app.layout
        .open_tab_in_secondary(insp_win, EditorTab::Profiler);

    // Pop out a CustomWindow into a second secondary OS window.
    let custom = EditorTab::CustomWindow {
        window_id: "win:12:900".into(),
        title: "Custom Tool".into(),
    };
    app.layout.focus_or_open(custom.clone());
    let custom_win = app
        .layout
        .pop_out_tab(&custom, None)
        .expect("pop out custom");

    // Closing secondary window 1 docks Inspector back into main, closes Profiler, and never quits.
    assert!(app.on_secondary_window_close_requested(SecondaryWindowId(insp_win)));
    assert!(!app.state.quit_requested);
    assert_eq!(
        app.layout.find_tab_window(&EditorTab::Inspector),
        Some(None)
    );
    assert_eq!(app.layout.find_tab_window(&EditorTab::Profiler), None);

    // Closing secondary window 2 closes the CustomWindow via NativeGuiCommand and never quits.
    assert!(app.on_secondary_window_close_requested(SecondaryWindowId(custom_win)));
    assert!(!app.state.quit_requested);
    let mut saw_custom_close = false;
    while let Some(cmd) = bridge.pop_native_command() {
        if matches!(
            cmd.command,
            NativeGuiCommand::CustomWindowClose { ref window_id, .. } if window_id == "win:12:900"
        ) {
            saw_custom_close = true;
        }
    }
    assert!(
        saw_custom_close,
        "closing secondary CustomWindow must send CustomWindowClose"
    );

    // Closing main window with clean scene proceeds immediately.
    assert!(app.on_main_close_requested());
    assert!(!app.state.pending_quit_confirm);

    // Closing main window with a dirty scene intercepts close and opens the Unsaved Changes modal.
    app.state.scenes[0].is_dirty = true;
    assert!(!app.on_main_close_requested());
    assert!(app.state.pending_quit_confirm);
    let modal_out = stable_frame(&mut app);
    let modal_texts = collect_shape_texts(&modal_out);
    assert!(
        modal_texts.iter().any(|t| t == "Save & Quit"),
        "dirty main close must show Unsaved Changes confirmation modal, got: {modal_texts:?}"
    );
}

#[test]
fn multi_window_review_regressions_maximize_open_fail_blit_step_and_save_quit() {
    use unbound_app::overlay::{EditorOverlay, SecondaryWindowCommand, SecondaryWindowId};

    let mut app = fixture();
    app.state.scenes[0].path = "Assets/Scenes/DemoScene.unity".into();

    // 1. P1-3: Shift+Space while hovering a secondary OS window must NOT duplicate the tab into main.
    let game_id = app
        .layout
        .pop_out_tab(&EditorTab::Game, None)
        .expect("pop out Game");
    assert_eq!(
        app.layout.find_tab_window(&EditorTab::Game),
        Some(Some(game_id))
    );
    app.layout.hovered_window = Some(game_id);
    app.layout.hovered_tab = Some(EditorTab::Game);
    app.layout.toggle_maximize_hovered();
    assert!(
        app.layout.maximized_tab.is_none(),
        "Shift+Space over secondary OS window must not maximize into main dock_state"
    );
    assert_eq!(
        app.layout.find_tab_window(&EditorTab::Game),
        Some(Some(game_id)),
        "Game tab must remain solely in its secondary window"
    );
    assert!(
        app.layout.dock_state.find_tab(&EditorTab::Game).is_none(),
        "Game tab must not be duplicated into main dock_state"
    );
    app.layout.toggle_maximize_tab(EditorTab::Game);
    assert!(
        app.layout.maximized_tab.is_none(),
        "toggle_maximize_tab must ignore tabs living in secondary windows"
    );
    assert!(app.layout.dock_state.find_tab(&EditorTab::Game).is_none());

    // 2. P2-1: Allocation-free title matching reflects active tab changes accurately.
    {
        let sec = app.layout.secondary_window(game_id).expect("game window");
        assert!(sec.matches_title("Game — Unbound Editor"));
        assert!(!sec.matches_title("Scene — Unbound Editor"));
        assert!(!sec.matches_title("Unbound Editor"));
    }

    // 3. P1-4: Secondary window open failure docks tabs back immediately and avoids retry loops.
    let mut cmds = Vec::new();
    app.drain_window_commands(&mut cmds);
    assert!(cmds.iter().any(
        |c| matches!(c, SecondaryWindowCommand::Open(s) if s.id == SecondaryWindowId(game_id))
    ));
    app.on_secondary_window_open_failed(SecondaryWindowId(game_id), "surface format mismatch");
    assert_eq!(
        app.layout.find_tab_window(&EditorTab::Game),
        Some(None),
        "failed secondary open must dock tabs safely back into main"
    );
    assert!(app.layout.secondary_window(game_id).is_none());
    cmds.clear();
    app.drain_window_commands(&mut cmds);
    assert!(
        cmds.is_empty(),
        "subsequent drain_window_commands must not retry failed window open, got {cmds:?}"
    );

    // 4. P1-1: Per-step blit counter advances even when main window render() is skipped (minimized).
    let scene_id = app
        .layout
        .pop_out_tab(&EditorTab::Scene, None)
        .expect("pop out Scene");
    app.step_counter = app.step_counter.wrapping_add(1);
    assert_ne!(app.last_gpu_blit_step, app.step_counter);
    app.last_gpu_blit_step = app.step_counter;
    // Next step without main render(): step_counter advances again so secondary blit runs again.
    app.step_counter = app.step_counter.wrapping_add(1);
    assert_ne!(
        app.last_gpu_blit_step, app.step_counter,
        "secondary window must blit fresh GPU targets on consecutive steps when main render is skipped"
    );

    // 5. P2-3 & P2-4: viewport_contains_point distinguishes secondary viewport rects vs other windows,
    //    and minimizing/unfocusing clears stale hover/rect state.
    let insp_id = app
        .layout
        .pop_out_tab(&EditorTab::Inspector, None)
        .expect("pop out Inspector");
    app.scene_viewport_window = Some(scene_id);
    app.scene_viewport_ppp = 1.0;
    app.state.scene_viewport_rect = Some(Rect::from_min_size(pos2(10.0, 20.0), vec2(400.0, 300.0)));
    app.state.scene_viewport_hovered = true;
    assert!(app.viewport_contains_point(Some(SecondaryWindowId(scene_id)), Some((50.0, 60.0))));
    assert!(!app.viewport_contains_point(Some(SecondaryWindowId(insp_id)), Some((50.0, 60.0))));
    assert!(!app.viewport_contains_point(None, Some((50.0, 60.0))));
    app.handle_secondary_window_state_event(
        SecondaryWindowId(scene_id),
        &winit::event::WindowEvent::Focused(false),
    );
    assert!(
        !app.state.scene_viewport_hovered,
        "unfocusing secondary Scene window must clear stale hover"
    );
    app.state.scene_viewport_hovered = true;
    app.handle_secondary_window_state_event(
        SecondaryWindowId(scene_id),
        &winit::event::WindowEvent::Resized(winit::dpi::PhysicalSize::new(0, 0)),
    );
    assert!(
        !app.state.scene_viewport_hovered && app.state.scene_viewport_rect.is_none(),
        "minimizing secondary Scene window (0x0) must clear stale hover and rect"
    );

    // 6. P2-5: Save & Quit waits for CommandApplied and only quits when save succeeds.
    app.state.quit_requested = false;
    app.state.pending_quit_save_remaining = 1;
    app.state.pending_quit_save_failed = false;
    assert!(
        !app.on_main_close_requested(),
        "in-flight Save & Quit must intercept duplicate close requests"
    );
    app.apply_native_response(crate::bridge::NativeGuiResponse::CommandApplied {
        label: SAVE_SCENES_QUIT_LABEL.into(),
        refresh: crate::bridge::RefreshFlags::NONE,
        error: Some("disk full".into()),
    });
    assert!(
        !app.state.quit_requested,
        "failed Save & Quit must keep the Editor open"
    );
    assert_eq!(app.state.pending_quit_save_remaining, 0);

    // Successful Save & Quit sets quit_requested = true after all pending saves complete.
    app.state.pending_quit_save_remaining = 2;
    app.state.pending_quit_save_failed = false;
    app.apply_native_response(crate::bridge::NativeGuiResponse::CommandApplied {
        label: SAVE_PREFAB_QUIT_LABEL.into(),
        refresh: crate::bridge::RefreshFlags::NONE,
        error: None,
    });
    assert!(
        !app.state.quit_requested,
        "must wait for second save command"
    );
    app.apply_native_response(crate::bridge::NativeGuiResponse::CommandApplied {
        label: SAVE_SCENES_QUIT_LABEL.into(),
        refresh: crate::bridge::RefreshFlags::NONE,
        error: None,
    });
    assert!(
        app.state.quit_requested,
        "successful Save & Quit must set quit_requested once all saves complete"
    );
}

fn seed_core_windows(app: &mut EditorApp) {
    use crate::state::{
        AudioMixerStateData, BakedLightmapEntry, LightExplorerData, LightExplorerEmissiveRow,
        LightExplorerLightProbeRow, LightExplorerLightRow, LightExplorerProbeRow,
        LightingStateData, LiveAudioMixerAsset, LiveAudioMixerGroup, LiveAudioMixerSnapshot,
        LiveAudioSourceRow, NavMeshAreaEntry, NavMeshStateData, OcclusionStateData,
        OcclusionVolumeRow, PHYSICS_DEBUG_DYNAMIC, PHYSICS_DEBUG_STATIC, PhysicsDebugStatsData,
        ProfilerSample,
    };
    app.apply_native_response(crate::bridge::NativeGuiResponse::NavMeshState {
        data: NavMeshStateData {
            loaded: true,
            has_data: true,
            tile_count: 4,
            polygon_count: 128,
            vertex_count: 384,
            triangle_count: 256,
            source_count: 12,
            agent_radius: 0.5,
            agent_height: 2.0,
            agent_slope: 45.0,
            agent_climb: 0.4,
            show_overlay: true,
            static_only: false,
            collect_geometry: 0,
            active_tab: 0,
            areas: vec![
                NavMeshAreaEntry {
                    index: 0,
                    name: "Walkable".into(),
                    cost: 1.0,
                    builtin: true,
                },
                NavMeshAreaEntry {
                    index: 3,
                    name: "Mud".into(),
                    cost: 4.0,
                    builtin: false,
                },
            ],
        },
    });
    app.apply_native_response(crate::bridge::NativeGuiResponse::LightingState {
        data: LightingStateData {
            loaded: true,
            active_tab: 0,
            has_settings_asset: true,
            baked_gi: true,
            realtime_gi: false,
            lightmaps_mode: "CombinedDirectional".into(),
            lightmap_max_size: 1024,
            lightmap_resolution: 40.0,
            max_bounces: 2,
            ambient_occlusion: true,
            is_baking: false,
            lightmap_count: 1,
            light_probe_count: 16,
            last_bake_ms: 142.5,
            lightmaps: vec![BakedLightmapEntry {
                index: 0,
                width: 1024,
                height: 1024,
                has_color: true,
                has_dir: true,
                has_shadow_mask: false,
            }],
        },
    });
    app.apply_native_response(crate::bridge::NativeGuiResponse::LightExplorerState {
        data: LightExplorerData {
            loaded: true,
            lights: vec![LightExplorerLightRow {
                go_id: "Directional Light".into(),
                comp_id: "Light".into(),
                go_name: "Directional Light".into(),
                go_path: "Lighting/Directional Light".into(),
                active: true,
                enabled: true,
                layer: 0,
                is_static: false,
                light_type: "Directional".into(),
                light_mode: "Mixed".into(),
                color: [1.0, 0.95, 0.9, 1.0],
                intensity: 1.5,
                range: 10.0,
                shadows: "Soft".into(),
            }],
            reflection_probes: vec![LightExplorerProbeRow {
                go_id: "Probe1".into(),
                comp_id: "RP1".into(),
                go_name: "Hall Probe".into(),
                go_path: "Lighting/Hall Probe".into(),
                active: true,
                enabled: true,
                mode: "Baked".into(),
                resolution: 256,
                intensity: 1.0,
                box_projection: true,
            }],
            light_probes: vec![LightExplorerLightProbeRow {
                go_id: "LPG1".into(),
                comp_id: "LP1".into(),
                go_name: "Room Probes".into(),
                go_path: "Lighting/Room Probes".into(),
                active: true,
                enabled: true,
                probe_count: 16,
            }],
            emissives: vec![LightExplorerEmissiveRow {
                go_id: "Lamp".into(),
                comp_id: "MR1".into(),
                go_name: "Neon Lamp".into(),
                go_path: "Level A/Neon Lamp".into(),
                material_name: "LampGlow".into(),
                emission_color: [0.2, 0.8, 1.0, 1.0],
            }],
        },
    });
    app.apply_native_response(crate::bridge::NativeGuiResponse::AudioMixerState {
        data: AudioMixerStateData {
            loaded: true,
            master_volume_db: -2.0,
            master_paused: false,
            master_peak_left: 0.45,
            master_peak_right: 0.42,
            selected_mixer_idx: 0,
            mixers: vec![LiveAudioMixerAsset {
                name: "MainMixer".into(),
                path: "Assets/Audio/MainMixer.mixer".into(),
                groups: vec![LiveAudioMixerGroup {
                    name: "SFX".into(),
                    path: "Master/SFX".into(),
                    group_id: "sfx-1".into(),
                    handle: 101,
                    volume_db: -3.5,
                    pitch: 1.0,
                    muted: false,
                    solo: false,
                    bypass_effects: false,
                    peak_left: 0.35,
                    peak_right: 0.30,
                }],
                snapshots: vec![LiveAudioMixerSnapshot {
                    name: "Default".into(),
                    active: true,
                }],
            }],
            sources: vec![LiveAudioSourceRow {
                go_id: "Audio".into(),
                comp_id: "AudioSource".into(),
                go_name: "Audio".into(),
                go_path: "Audio".into(),
                clip_name: "Theme".into(),
                enabled: true,
                volume: 0.8,
                pitch: 1.0,
                mute: false,
                looping: true,
                is_playing: true,
                mixer_group: "SFX".into(),
            }],
        },
    });
    app.apply_native_response(crate::bridge::NativeGuiResponse::PhysicsDebugStats {
        data: PhysicsDebugStatsData {
            loaded: true,
            rigidbodies_3d: 6,
            awake_3d: 4,
            sleeping_3d: 1,
            kinematic_3d: 1,
            static_colliders_3d: 18,
            dynamic_colliders_3d: 6,
            triggers_3d: 2,
            contacts_3d: 5,
            rigidbodies_2d: 2,
            awake_2d: 1,
            sleeping_2d: 1,
            kinematic_2d: 0,
            static_colliders_2d: 3,
            dynamic_colliders_2d: 2,
            triggers_2d: 1,
            overlay_flags: PHYSICS_DEBUG_STATIC | PHYSICS_DEBUG_DYNAMIC,
            active_tab: 0,
            matrix_is_2d: false,
        },
    });
    app.apply_native_response(crate::bridge::NativeGuiResponse::OcclusionState {
        data: OcclusionStateData {
            loaded: true,
            active_tab: 1,
            smallest_occluder: 5.0,
            smallest_hole: 0.25,
            backface_threshold: 100.0,
            occluder_static_count: 14,
            occludee_static_count: 22,
            occlusion_area_count: 2,
            occlusion_portal_count: 1,
            baked_cell_count: 64,
            has_baked_data: true,
            data_size_kb: 48,
            show_visualization: true,
            show_camera_volumes: true,
            show_visibility_lines: false,
            show_portals: true,
            object_filter: 0,
            volumes: vec![OcclusionVolumeRow {
                go_id: "OccArea1".into(),
                name: "Main Hall Area".into(),
                kind: "OcclusionArea".into(),
                open: true,
                size: [20.0, 6.0, 20.0],
            }],
        },
    });

    // Seed Profiler ring buffer with realistic per-phase samples.
    for i in 0..12 {
        app.state.profiler_history.push_back(ProfilerSample {
            detailed: true,
            fps: 115.0,
            frame_ms: 8.5 + i as f32 * 0.2,
            ui_ms: 0.4,
            scripts_ms: 1.8,
            physics_ms: 1.1,
            rendering_ms: 3.4,
            animation_ms: 0.7,
            audio_ms: 0.3,
            canvas_ui_ms: 0.6,
            wait_ms: 0.6,
            render_thread_ms: 2.2,
            draw_calls: 24,
            batches: 18,
            set_pass_calls: 6,
            triangles: 14_200,
            vertices: 28_400,
            memory_mb: 32.5,
            native_memory_mb: 120.0,
            gc_reserved_mb: 64.0,
            gc_alloc_bytes: 2048,
            ..Default::default()
        });
    }
}

fn seed_frame_debugger() {
    use unbound_runtime::frame_debugger::{
        self, FrameDebugDrawEvent, FrameDebugPassInfo, FrameDebuggerSnapshot,
    };
    // Seed Frame Debugger live snapshot & enable it.
    frame_debugger::publish_snapshot(FrameDebuggerSnapshot {
        frame_number: 42,
        is_scene_view: true,
        target_width: 1280,
        target_height: 720,
        total_draws: 2,
        executed_draws: 2,
        set_pass_calls: 1,
        total_triangles: 1024,
        total_vertices: 2048,
        passes: vec![FrameDebugPassInfo {
            pass_index: 0,
            label: "Scene View Color Pass".into(),
            is_shadow_pass: false,
            is_scene_view: true,
            width: 1280,
            height: 720,
            samples: 1,
            color_format: "Rgba16Float".into(),
            depth_format: "Depth32Float".into(),
            first_event: 1,
            draw_count: 2,
        }],
        events: vec![
            FrameDebugDrawEvent {
                event_index: 1,
                pass_index: 0,
                shader_name: "Standard".into(),
                pass_name: "FORWARD".into(),
                light_mode: "ForwardBase".into(),
                mesh_handle: 11,
                material_handle: 21,
                submesh: 0,
                vertex_count: 1024,
                index_count: 1536,
                triangle_count: 512,
                instances: 1,
                viewport: [0.0, 0.0, 1280.0, 720.0],
                topology: 0,
                cull: 2,
                zwrite: true,
                ztest: 4,
                blend: None,
                blend_op: [0, 0],
                color_mask: 0x0F,
                stencil_enabled: false,
                stencil_ref: 0,
                wireframe: false,
                set_pass_changed: true,
                is_shadow_pass: false,
            },
            FrameDebugDrawEvent {
                event_index: 2,
                pass_index: 0,
                shader_name: "Unlit/Color".into(),
                pass_name: "BASE".into(),
                light_mode: "Always".into(),
                mesh_handle: 12,
                material_handle: 22,
                submesh: 0,
                vertex_count: 1024,
                index_count: 1536,
                triangle_count: 512,
                instances: 1,
                viewport: [0.0, 0.0, 1280.0, 720.0],
                topology: 0,
                cull: 2,
                zwrite: true,
                ztest: 4,
                blend: Some([5, 10, 1, 0]),
                blend_op: [0, 0],
                color_mask: 0x0F,
                stencil_enabled: false,
                stencil_ref: 0,
                wireframe: false,
                set_pass_changed: false,
                is_shadow_pass: false,
            },
        ],
    });
}

#[test]
fn core_builtin_windows_live_render_zero_overhead_gates_and_popout() {
    use unbound_runtime::frame_debugger;

    let mut app = fixture();

    // 1. Default workspace: heavy live telemetry gates are OFF when core windows are closed.
    app.dispatch_bridge_requests();
    let _ = stable_frame(&mut app);
    assert!(
        !frame_debugger::is_enabled(),
        "Frame Debugger capture must stay disabled when closed"
    );
    assert!(
        !app.last_profiler_detailed_synced,
        "Profiler detailed timing must stay off when Profiler is closed"
    );

    // 2. Quick Search & env-name discovery for the two new built-in core windows.
    assert_eq!(
        EditorTab::from_env_name("physicsdebugger"),
        Some(EditorTab::PhysicsDebugger)
    );
    assert_eq!(
        EditorTab::from_env_name("occlusionculling"),
        Some(EditorTab::OcclusionCulling)
    );
    assert_eq!(EditorTab::PhysicsDebugger.title(), "Physics Debugger");
    assert_eq!(EditorTab::OcclusionCulling.title(), "Occlusion Culling");

    // 3. Populate live typed data for all 8 built-in core windows via NativeGuiResponse.
    seed_core_windows(&mut app);

    seed_frame_debugger();

    // 4. Open and render every one of the 8 built-in core windows (including sub-tabs) and assert live output.
    app.state.animation_clip_path = "Assets/Gameplay/Walk.anim".into();
    app.apply_native_response(NativeGuiResponse::AnimationClip {
        path: app.state.animation_clip_path.clone(),
        data: json!({
            "name": "Walk",
            "length": 1.0,
            "sampleRate": 60.0,
            "curves": [{
                "relativePath": "",
                "componentType":"Transform",
                "propertyName": "m_LocalPosition.x",
                "keys": [{"time": 0.0, "value": 0.0}, {"time": 1.0, "value": 2.0}]
            }]
        }),
    });
    app.state.lighting_state.active_tab = 0;
    let core_tabs = [
        (EditorTab::Profiler, "CPU Frame Breakdown"),
        (EditorTab::FrameDebugger, "Scene View Color Pass"),
        (EditorTab::Navigation, "Agent Radius"),
        (EditorTab::Lighting, "Global Illumination"),
        (EditorTab::LightExplorer, "Directional Light"),
        (EditorTab::Animation, "Dopesheet"),
        (EditorTab::AudioMixer, "MainMixer"),
        (EditorTab::PhysicsDebugger, "3D Physics"),
        (EditorTab::OcclusionCulling, "Smallest Occluder"),
    ];
    app.state.frame_debugger_enabled = true;
    app.state.frame_debugger_step_limit = 1;

    for (tab, expected_substr) in core_tabs {
        app.layout.focus_or_open(tab.clone());
        app.dispatch_bridge_requests();
        let out = stable_frame(&mut app);
        let texts = collect_shape_texts(&out);
        assert!(
            texts.iter().any(|t| t.contains(expected_substr)),
            "Core window {tab:?} should render live text containing '{expected_substr}', got sample: {:?}",
            &texts[..texts.len().min(30)]
        );
    }

    // Exercise secondary sub-tabs of Navigation, Lighting, LightExplorer, PhysicsDebugger, OcclusionCulling.
    for nav_tab in 0..=2u8 {
        app.state.nav_state.active_tab = nav_tab;
        app.layout.focus_or_open(EditorTab::Navigation);
        let _ = stable_frame(&mut app);
    }
    for light_tab in 0..=2u8 {
        app.state.lighting_state.active_tab = light_tab;
        app.layout.focus_or_open(EditorTab::Lighting);
        let _ = stable_frame(&mut app);
    }
    for le_tab in 0..=3usize {
        app.ctx.data_mut(|d| {
            d.insert_temp(egui::Id::NULL.with("light_explorer_filter_tab"), le_tab);
        });
        app.layout.focus_or_open(EditorTab::LightExplorer);
        let _ = stable_frame(&mut app);
    }
    app.state.physics_debug.active_tab = 1;
    app.layout.focus_or_open(EditorTab::PhysicsDebugger);
    let _ = stable_frame(&mut app);
    for occ_tab in 0..=2u8 {
        app.state.occlusion_state.active_tab = occ_tab;
        app.layout.focus_or_open(EditorTab::OcclusionCulling);
        let _ = stable_frame(&mut app);
    }

    // 5. Verify live Frame Debugger step limit & Profiler detailed timing gate when active (including popped out).
    app.layout.focus_or_open(EditorTab::FrameDebugger);
    app.dispatch_bridge_requests();
    assert!(
        frame_debugger::is_enabled(),
        "Frame Debugger capture must be enabled while tab is visible and toggle is on"
    );
    assert_eq!(frame_debugger::step_limit(), 1);

    let prof_win = app
        .layout
        .pop_out_tab(&EditorTab::Profiler, None)
        .expect("pop out Profiler");
    app.dispatch_bridge_requests();
    assert!(
        app.last_profiler_detailed_synced,
        "Profiler detailed timing must stay on when Profiler is visible in a popped-out E016 window"
    );
    app.layout.dock_back_window(prof_win);

    // 6. Verify E016 multi-window pop-out & dock-back for PhysicsDebugger, OcclusionCulling, and Profiler.
    let phys_win = app
        .layout
        .pop_out_tab(&EditorTab::PhysicsDebugger, None)
        .expect("pop out PhysicsDebugger");
    let occ_win = app
        .layout
        .pop_out_tab(&EditorTab::OcclusionCulling, None)
        .expect("pop out OcclusionCulling");
    assert!(app.layout.is_tab_visible(&EditorTab::PhysicsDebugger));
    assert!(app.layout.is_tab_visible(&EditorTab::OcclusionCulling));
    app.layout.dock_back_window(phys_win);
    app.layout.dock_back_window(occ_win);
    assert_eq!(
        app.layout.find_tab_window(&EditorTab::PhysicsDebugger),
        Some(None)
    );
    assert_eq!(
        app.layout.find_tab_window(&EditorTab::OcclusionCulling),
        Some(None)
    );

    // 7. Verify closing FrameDebugger, Profiler, and Animation cleanly disables heavy capture & restores animation pose.
    app.state.animation_preview_active = true;
    app.state.animation_playing = true;
    app.state.animation_clip_path = "Assets/Gameplay/Walk.anim".into();
    while app.bridge.pop_native_command().is_some() {}

    app.layout.close_tab(&EditorTab::FrameDebugger);
    app.layout.close_tab(&EditorTab::Profiler);
    app.layout.close_tab(&EditorTab::Animation);
    app.dispatch_bridge_requests();
    let _ = stable_frame(&mut app);

    assert!(
        !frame_debugger::is_enabled(),
        "Closing Frame Debugger tab must immediately disable GPU capture"
    );
    assert_eq!(
        frame_debugger::step_limit(),
        0,
        "Closing Frame Debugger tab must reset step limit to unlimited (0)"
    );
    assert!(
        !app.last_profiler_detailed_synced,
        "Closing Profiler tab must immediately disable detailed CPU timing"
    );
    assert!(
        !app.state.animation_preview_active && !app.state.animation_playing,
        "Closing Animation tab must exit live preview mode"
    );
    let mut saw_anim_stop = false;
    let mut saw_profiler_off = false;
    while let Some(cmd) = app.bridge.pop_native_command() {
        match cmd.command {
            NativeGuiCommand::AnimationPreviewSample { active: false, .. } => saw_anim_stop = true,
            NativeGuiCommand::EditorCameraSet { patch }
                if patch.profiler_detailed_timing == Some(false) =>
            {
                saw_profiler_off = true;
            }
            _ => {}
        }
    }
    assert!(
        saw_anim_stop,
        "Closing Animation tab while previewing must dispatch AnimationPreviewSample(active=false)"
    );
    assert!(
        saw_profiler_off,
        "Closing Profiler tab must send profiler_detailed_timing=false over UBC1"
    );
}

#[test]
fn legacy_theme_preferences_tab_deserializes_to_preferences() {
    let tab: EditorTab = serde_json::from_str("\"ThemePreferences\"").unwrap();
    assert_eq!(tab, EditorTab::Preferences);
    assert_eq!(
        EditorTab::from_env_name("themepreferences"),
        Some(EditorTab::Preferences)
    );
    assert_eq!(
        EditorTab::from_env_name("preferences"),
        Some(EditorTab::Preferences)
    );
    assert_eq!(
        EditorTab::from_env_name("shortcuts"),
        Some(EditorTab::ShortcutsManager)
    );
}

#[test]
fn preferences_window_renders_all_sections_docked_and_popped_out() {
    use crate::panels::preferences::PreferencesSection;

    let mut app = fixture();
    app.layout.focus_or_open(EditorTab::Preferences);

    let collect_texts = |output: &egui::FullOutput| -> Vec<String> {
        let mut texts = Vec::new();
        for clipped in &output.shapes {
            if let egui::epaint::Shape::Text(t) = &clipped.shape {
                texts.push(t.galley.text().to_owned());
            }
        }
        texts
    };

    for (section, expected_text) in [
        (PreferencesSection::General, "Auto Refresh"),
        (PreferencesSection::ExternalTools, "External Script Editor"),
        (PreferencesSection::Colors, "Playmode tint"),
        (PreferencesSection::SceneView, "Camera Speed"),
        (
            PreferencesSection::GiCacheAndAssetPipeline,
            "Global Cache Folder",
        ),
        (PreferencesSection::Diagnostics, "Log Verbosity"),
    ] {
        app.state.preferences_ui.active_section = section;
        frame(&mut app, 1).textures_delta.clear();
        let mut out = frame(&mut app, 1);
        out.textures_delta.clear();
        let texts = collect_texts(&out);
        assert!(
            texts.iter().any(|t| t.contains(expected_text)),
            "Preferences section {section:?} did not render expected label '{expected_text}'"
        );
    }

    // Pop out Preferences into a secondary OS window and verify secondary UI pass renders cleanly.
    let sec_id = app
        .layout
        .pop_out_tab(&EditorTab::Preferences, None)
        .expect("pop out Preferences");
    app.state.preferences_ui.active_section = PreferencesSection::Colors;
    frame(&mut app, 1).textures_delta.clear();
    app.secondary_ui_frame(sec_id, secondary_input(sec_id, 960., 700., 1))
        .expect("secondary Preferences frame 1")
        .textures_delta
        .clear();
    let mut sec_out = app
        .secondary_ui_frame(sec_id, secondary_input(sec_id, 960., 700., 1))
        .expect("secondary Preferences frame 2");
    sec_out.textures_delta.clear();
    let sec_texts = collect_texts(&sec_out);
    assert!(
        sec_texts.iter().any(|t| t.contains("Playmode tint")),
        "Popped-out Preferences window must render active Colors section"
    );
}

#[test]
fn shortcuts_manager_renders_keyboard_map_conflict_badge_rebind_and_popout() {
    use crate::panels::preferences::PendingRebindCapture;
    use crate::shortcuts::{ShortcutChord, ShortcutKey};

    let mut app = fixture();
    app.layout.focus_or_open(EditorTab::ShortcutsManager);

    // Create a custom profile with an intentional conflict on key G (Move + Rotate)
    app.state.shortcuts_store.create_profile("Verify").unwrap();
    app.state.shortcuts_store.set_binding(
        "Tools/Move",
        Some(ShortcutChord::key(ShortcutKey::G)),
        Some(ShortcutChord::key(ShortcutKey::W)),
    );
    app.state.shortcuts_store.set_binding(
        "Tools/Rotate",
        Some(ShortcutChord::key(ShortcutKey::G)),
        Some(ShortcutChord::key(ShortcutKey::E)),
    );
    app.state.recompile_shortcuts();
    assert_eq!(app.state.shortcuts_compiled.conflict_count(), 2);

    // Enter active rebind capture state for Scale Tool
    app.state.shortcuts_ui.capturing = Some(PendingRebindCapture {
        command_id: "Tools/Scale".into(),
        display_name: "Scale Tool".into(),
        default_chord: Some(ShortcutChord::key(ShortcutKey::R)),
    });

    frame(&mut app, 1).textures_delta.clear();
    let mut out = frame(&mut app, 1);
    out.textures_delta.clear();
    let texts: Vec<String> = out
        .shapes
        .iter()
        .filter_map(|s| match &s.shape {
            egui::epaint::Shape::Text(t) => Some(t.galley.text().to_owned()),
            _ => None,
        })
        .collect();

    assert!(
        texts.iter().any(|t| t.contains("Conflicts (2)")),
        "Shortcuts Manager must render conflict count badge"
    );
    assert!(
        texts
            .iter()
            .any(|t| t.contains("Listening for new shortcut")),
        "Shortcuts Manager must render live rebind capture banner"
    );
    // Verify ANSI keyboard map keycaps rendered
    for cap in ["Esc", "F1", "F12", "Space", "Enter", "PgUp", "Del"] {
        assert!(
            texts.iter().any(|t| t == cap),
            "Visual keyboard map missing expected keycap '{cap}'"
        );
    }

    // Pop out Shortcuts Manager to a secondary OS window and verify it renders cleanly there too.
    app.state.shortcuts_ui.capturing = None;
    let sec_id = app
        .layout
        .pop_out_tab(&EditorTab::ShortcutsManager, None)
        .expect("pop out ShortcutsManager");
    frame(&mut app, 1).textures_delta.clear();
    app.secondary_ui_frame(sec_id, secondary_input(sec_id, 1040., 720., 1))
        .expect("secondary ShortcutsManager frame 1")
        .textures_delta
        .clear();
    let mut sec_out = app
        .secondary_ui_frame(sec_id, secondary_input(sec_id, 1040., 720., 1))
        .expect("secondary ShortcutsManager frame 2");
    sec_out.textures_delta.clear();
    let sec_texts: Vec<String> = sec_out
        .shapes
        .iter()
        .filter_map(|s| match &s.shape {
            egui::epaint::Shape::Text(t) => Some(t.galley.text().to_owned()),
            _ => None,
        })
        .collect();
    assert!(
        sec_texts.iter().any(|t| t.contains("Conflicts (2)")),
        "Popped-out Shortcuts Manager must render conflict badge and keyboard map"
    );

    // P1-1 regression check: hiding/switching away from ShortcutsManager during an active
    // rebind capture must immediately cancel capture so normal editor shortcuts keep working.
    let mut app2 = fixture();
    app2.layout.focus_or_open(EditorTab::ShortcutsManager);
    app2.state.shortcuts_ui.capturing = Some(PendingRebindCapture {
        command_id: "Tools/Scale".into(),
        display_name: "Scale Tool".into(),
        default_chord: Some(ShortcutChord::key(ShortcutKey::R)),
    });
    app2.layout.focus_or_open(EditorTab::Scene);
    assert!(!app2.layout.is_tab_visible(&EditorTab::ShortcutsManager));
    let mut raw = input(1);
    raw.events.push(egui::Event::Key {
        key: egui::Key::E,
        physical_key: Some(egui::Key::E),
        pressed: true,
        repeat: false,
        modifiers: egui::Modifiers::NONE,
    });
    app2.ui_frame(raw).textures_delta.clear();
    assert!(
        !app2.state.is_capturing_shortcut(),
        "switching away from ShortcutsManager must clear stale capture state"
    );
    assert_eq!(
        app2.state.active_tool,
        EditorTool::Rotate,
        "normal shortcuts must resume once stale capture is cleared"
    );
}

#[path = "window_tests.rs"]
mod window_tests;

/// Optional full-window gallery. Run this test alone because the frame debugger
/// snapshot is shared with the renderer and other debugger tests.
#[test]
fn workspace_gallery() {
    let Some(dir) = std::env::var_os("UNBOUND_UI_GALLERY").map(std::path::PathBuf::from) else {
        return;
    };
    use EditorTab::*;
    use egui_dock::{DockState, NodeIndex};
    use unbound_runtime::editor_gui_ubi1::{NativeImporterData, NativeImporterPayload as Payload};
    let image_from_env = |key: &str| {
        std::env::var_os(key).map(|path| {
            let p = image::open(path).unwrap().into_rgba8();
            ColorImage::from_rgba_unmultiplied(
                [p.width() as usize, p.height() as usize],
                p.as_raw(),
            )
        })
    };
    let scene = image_from_env("UNBOUND_UI_SCENE");
    let model = image_from_env("UNBOUND_UI_MODEL");
    let plan = image_from_env("UNBOUND_UI_PLAN");
    for (name, tab) in [
        ("01-scene", Scene),
        ("02-preferences", Preferences),
        ("03-shortcuts", ShortcutsManager),
        ("04-profiler", Profiler),
        ("05-frame", FrameDebugger),
        ("06-mixer", AudioMixer),
        ("07-physics", PhysicsDebugger),
        ("08-occlusion", OcclusionCulling),
        ("09-bake", OcclusionCulling),
        ("10-objects", OcclusionCulling),
        ("11-navigation", Navigation),
        ("12-lighting", Lighting),
        ("13-lights", LightExplorer),
        ("14-animation", Animation),
        ("15-curves", Animation),
        ("16-animator", Animator),
        ("17-settings", ProjectSettings),
        ("18-build", BuildSettings),
        ("19-packages", PackageManager),
        ("20-validator", SceneValidator),
        ("21-asset", Inspector),
        ("22-search", Scene),
        ("23-prewarm", Scene),
        (
            "24-host",
            CustomWindow {
                window_id: "tool".into(),
                title: "Material Window".into(),
            },
        ),
        ("25-game", Game),
        ("26-environment", Lighting),
        ("27-texture", Inspector),
        ("28-audio", Inspector),
        ("29-hierarchy", Profiler),
        ("30-raw", Profiler),
        ("31-matrix", PhysicsDebugger),
        ("32-console", Console),
        ("33-maps", Lighting),
    ] {
        let mut app = match tab {
            ProjectSettings | BuildSettings | Animator => profile_fixture(tab.clone()),
            _ => fixture(),
        };
        seed_core_windows(&mut app);
        let view = if matches!(name, "08-occlusion" | "11-navigation" | "32-console") {
            plan.as_ref().or(scene.as_ref())
        } else {
            scene.as_ref()
        };
        let preview = match name {
            "21-asset" => model.as_ref(),
            "27-texture" => plan.as_ref(),
            _ => None,
        }
        .map(|im| {
            app.ctx
                .load_texture("asset", im.clone(), TextureOptions::LINEAR)
        });
        let texture = view.map(|im| {
            app.ctx
                .load_texture("viewport", im.clone(), TextureOptions::LINEAR)
        });
        let s = &mut app.state;
        s.scene_viewport_texture_id = texture.as_ref().map(|t| t.id());
        s.game_viewport_texture_id = s.scene_viewport_texture_id;
        if let Some(image) = view {
            s.scene_viewport_texture_size = (image.width() as u32, image.height() as u32);
            s.game_viewport_texture_size = s.scene_viewport_texture_size;
        }
        s.game_show_stats = true;
        match &tab {
            Scene => {
                if name == "22-search" {
                    s.quick_search_open = true;
                    s.quick_search_query = "player".into();
                }
                if name == "23-prewarm" {
                    use std::sync::atomic::Ordering::Release;
                    use unbound_runtime::prewarm::{PrewarmPhase, PrewarmProgress};
                    let handle = PrewarmProgress::new();
                    handle
                        .phase
                        .store(PrewarmPhase::TexturesAndAtlases as u8, Release);
                    handle.total.store(1024, Release);
                    handle.completed.store(642, Release);
                    *handle.current_asset.lock().unwrap() = "Assets/Gameplay/Floor.png".into();
                    app.prewarm_modal =
                        crate::panels::prewarm_modal::PrewarmModalState::new(Some(handle))
                            .with_show_delay(Duration::ZERO);
                }
            }
            Inspector | Lighting | Navigation | OcclusionCulling | PhysicsDebugger
                if name != "31-matrix" =>
            {
                let mut dock = DockState::new(vec![Scene, Game]);
                let surface = dock.main_surface_mut();
                let [left, _] = surface.split_right(NodeIndex::root(), 0.68, vec![tab.clone()]);
                surface.split_below(left, 0.77, vec![Project, Console]);
                app.layout.dock_state = dock;
                s.lighting_state.active_tab = match name {
                    "26-environment" => 1,
                    "33-maps" => 2,
                    _ => 0,
                };
                s.occlusion_state.active_tab = match name {
                    "08-occlusion" => 2,
                    "09-bake" => 1,
                    _ => 0,
                };
                if tab == Inspector {
                    let (path, kind, payload) = match name {
                        "21-asset" => (
                            "Assets/Gameplay/Tower.fbx",
                            "Model",
                            Payload::Model(Default::default()),
                        ),
                        "27-texture" => (
                            "Assets/Gameplay/Floor.png",
                            "Texture",
                            Payload::Texture(Default::default()),
                        ),
                        _ => (
                            "Assets/Gameplay/Footsteps.wav",
                            "Audio",
                            Payload::Audio(Default::default()),
                        ),
                    };
                    s.selected_ids.clear();
                    s.active_selection_id = None;
                    s.selected_asset_path = Some(path.into());
                    s.inspected_asset_path = Some(path.into());
                    let data = NativeImporterData {
                        asset_path: path.into(),
                        importer_type: kind.into(),
                        payload,
                        ..Default::default()
                    };
                    s.inspected_importer_draft = Some(data.clone());
                    s.inspected_importer_clean = Some(data);
                    s.asset_preview.expanded = true;
                    s.asset_preview.asset_path = path.into();
                    if kind == "Audio" {
                        let values: Vec<_> = (0..256)
                            .map(|i| 0.25 + 0.6 * (i as f32 / 23.).sin().abs())
                            .collect();
                        s.asset_preview.audio_waveform =
                            Some(unbound_runtime::editor_gui_ubi1::NativeAudioWaveform {
                                path: path.into(),
                                channels: 1,
                                duration: 2.,
                                frequency: 44100,
                                samples: 88200,
                                mins: values.iter().map(|v| -v).collect(),
                                maxs: values,
                                ..Default::default()
                            });
                    } else {
                        if let Some(image) = preview.as_ref() {
                            s.asset_preview.egui_texture_id = Some(image.id());
                            s.asset_preview.info.width = image.resolution()[0] as _;
                            s.asset_preview.info.height = image.resolution()[1] as _;
                        }
                    }
                }
            }
            Console => {
                app.layout.focus_or_open(Console);
                s.console_entries = (1..=8)
                    .map(|seq| unbound_mcp::ConsoleEntry {
                        seq,
                        timestamp_ms: seq * 1000,
                        level: if seq == 6 {
                            unbound_mcp::ConsoleLevel::Warning
                        } else {
                            unbound_mcp::ConsoleLevel::Log
                        },
                        message: format!("Loaded scene section {seq}"),
                        stack_trace: Some("Loader.Start () (at Assets/Loader.cs:42)".into()),
                    })
                    .collect();
                s.console_selected_seq = Some(6);
                s.console_counts.logs = 7;
                s.console_counts.warnings = 1;
            }
            Animator | BuildSettings | ProjectSettings => {
                s.settings_active_section = crate::state::ProjectSettingsSection::Quality;
                s.quality_settings_raw = json!({"levelNames":["Low","Medium","High","Ultra"],"currentLevelIndex":2,"settings":{"softParticles":true,"realtimeReflectionProbes":true}});
            }
            _ => app.layout.dock_state = DockState::new(vec![tab.clone()]),
        }
        match tab {
            PhysicsDebugger if name == "31-matrix" => {
                let mut dock = DockState::new(vec![Scene, Game]);
                dock.main_surface_mut()
                    .split_right(NodeIndex::root(), 0.46, vec![PhysicsDebugger]);
                app.layout.dock_state = dock;
                s.physics_debug.active_tab = 1;
                let names = [
                    "Default",
                    "TransparentFX",
                    "Ignore Raycast",
                    "Water",
                    "UI",
                    "Player",
                    "Terrain",
                    "Geometry",
                    "Props",
                    "Trigger",
                    "FX",
                    "Audio",
                    "Camera",
                    "Foliage",
                    "Glass",
                    "Volume",
                ];
                let masks: Vec<_> = names
                    .iter()
                    .enumerate()
                    .map(|(i, n)| {
                        json!({
                            "layer":i,"name":n,"mask":if i==4{0}else{-17}
                        })
                    })
                    .collect();
                s.physics_settings_raw = json!({"physics3d":{"layerCollisionMasks":masks}});
            }
            AudioMixer => {
                let mixer = &mut s.audio_mixer_state.mixers[0];
                for (i, name) in ["Music", "Ambience", "Foley", "Dialogue", "Wind", "UI"]
                    .into_iter()
                    .enumerate()
                {
                    let mut group = mixer.groups[0].clone();
                    group.name = name.into();
                    group.path = format!("Master/{name}");
                    group.volume_db = -2. * i as f32;
                    group.peak_left = 0.32 / (i + 1) as f32;
                    group.peak_right = 0.27 / (i + 1) as f32;
                    mixer.groups.push(group);
                }
            }
            LightExplorer => {
                s.active_selection_id = Some(s.light_explorer.lights[0].go_id.clone());
                for i in 1..16 {
                    let mut light = s.light_explorer.lights[0].clone();
                    light.go_name = format!("Walkway {i:02}");
                    light.go_id = light.go_name.clone();
                    light.comp_id = format!("Light {i}");
                    s.light_explorer.lights.push(light);
                }
            }
            Lighting if name == "33-maps" => {
                for i in 1..6 {
                    let mut map = s.lighting_state.lightmaps[0].clone();
                    map.index = i;
                    s.lighting_state.lightmaps.push(map);
                }
                s.lighting_state.lightmap_count = 6;
            }
            Profiler => {
                let mut sample = s.profiler_history[0].clone();
                for i in 12..240 {
                    sample.rendering_ms = 3.2 + ((i * 37 % 101) as f32) * 0.03;
                    sample.scripts_ms = if i % 29 == 0 { 10. } else { 2. };
                    sample.frame_ms = sample.rendering_ms + sample.scripts_ms + 5.;
                    s.profiler_history.push_back(sample.clone());
                }
                s.profiler_selected_idx = Some(164);
                use crate::panels::profiler::Detail;
                s.profiler_view.detail = match name {
                    "29-hierarchy" => Detail::Hierarchy,
                    "30-raw" => Detail::Raw,
                    _ => Detail::Timeline,
                };
            }
            FrameDebugger => {
                seed_frame_debugger();
                s.frame_debugger_snapshot =
                    unbound_runtime::frame_debugger::latest_snapshot(Some(true));
                s.frame_debugger_selected_event = Some(1);
                s.frame_debugger_enabled = true;
                s.frame_debugger_step_limit = 1;
            }
            CustomWindow { window_id, title } => {
                let mut dock = DockState::new(vec![Scene, Game]);
                dock.main_surface_mut().split_right(
                    NodeIndex::root(),
                    0.68,
                    vec![CustomWindow {
                        window_id: window_id.clone(),
                        title: title.clone(),
                    }],
                );
                app.layout.dock_state = dock;
                use crate::imgui_stream::{GuiCmd, GuiStreamSnapshot};
                let commands = vec![
                    GuiCmd {
                        id: "label".into(),
                        kind: "label".into(),
                        text: "Material properties".into(),
                        ..Default::default()
                    },
                    GuiCmd {
                        id: "rough".into(),
                        kind: "float".into(),
                        label: "Roughness".into(),
                        value: json!(0.5),
                        enabled: true,
                        ..Default::default()
                    },
                    GuiCmd {
                        id: "metal".into(),
                        kind: "toggle".into(),
                        label: "Metallic".into(),
                        value: json!(true),
                        enabled: true,
                        ..Default::default()
                    },
                ];
                s.custom_windows.push(crate::state::CustomWindowEntry {
                    window_id,
                    title,
                    stream: GuiStreamSnapshot {
                        commands,
                        ..Default::default()
                    },
                    ..Default::default()
                });
            }
            Animation => {
                s.animation_clip_path = "Assets/Gameplay/Walk.anim".into();
                s.animation_mode_curves = name == "15-curves";
                s.animation_playhead = 0.4;
                let curves:Vec<_>=(0..15).map(|k|{let axis=["x","y","z"][k%3];
                    let keys:Vec<_>=(0..=8).map(|i|json!({"time":i as f32/8.,"value":((i+k) as f32).sin()})).collect();
                    json!({"relativePath":format!("Joint {}",k/3),"componentType":"Transform","propertyName":format!("m_LocalPosition.{axis}"),"keys":keys})
                }).collect();
                let path = s.animation_clip_path.clone();
                app.apply_native_response(NativeGuiResponse::AnimationClip {
                    path,
                    data: json!({"name":"Walk","length":1.,"sampleRate":60.,"curves":curves}),
                });
            }
            SceneValidator => {
                let issues:Vec<_>=s.scenes[0].roots.iter().map(|node|json!({
                    "severity":"warning","objectPath":node.name,"code":"Missing","message":"Missing script"
                })).collect();
                app.apply_native_response(NativeGuiResponse::SceneValidate {
                    report: json!({
                        "warningCount":issues.len(),"issues":issues
                    }),
                });
            }
            PackageManager => {
                let names = [
                    "inputsystem",
                    "cinemachine",
                    "collections",
                    "burst",
                    "mathematics",
                    "timeline",
                    "ugui",
                    "test-framework",
                    "visualscripting",
                    "local-tools",
                    "navigation",
                    "probuilder",
                ];
                let packages: Vec<_> = names
                    .iter()
                    .enumerate()
                    .map(|(i, n)| {
                        json!({
                            "name":format!("com.example.{n}"),"version":"1.2.3","direct":i%3!=1,
                            "source":match i {8=>"git",9=>"local",_=>"registry"}
                        })
                    })
                    .collect();
                app.apply_native_response(NativeGuiResponse::PackagesList {
                    data: json!({"packages":packages}),
                });
            }
            _ => {}
        }
        let mut out = egui::FullOutput::default();
        for i in 0..5 {
            let mut raw = input(1);
            raw.screen_rect = Some(Rect::from_min_size(egui::Pos2::ZERO, vec2(1440., 900.)));
            raw.time = Some(1. + i as f64 * 0.1);
            if name == "16-animator" && (i == 2 || i == 3) {
                let pos = label_rect(&out, "Run").center();
                raw.events = vec![
                    egui::Event::PointerMoved(pos),
                    egui::Event::PointerButton {
                        pos,
                        button: egui::PointerButton::Primary,
                        pressed: i == 2,
                        modifiers: Default::default(),
                    },
                ];
            }
            out.append(app.ui_frame(raw));
        }
        capture(&mut app, out, 1440, 900, &dir.join(format!("{name}.png")));
    }
}
