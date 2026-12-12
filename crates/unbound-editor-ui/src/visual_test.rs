//! Render the actual editor without a project, window server, or managed domain.
//! Set UNBOUND_UI_CAPTURE to a PNG path in the run cache to also exercise the GPU pass.
//! UNBOUND_UI_SCENE supplies an optional viewport PNG. UI assets always come from the editor.
use super::*;
use crate::layout::LayoutPreset;
use egui::{ColorImage, RawInput, Rect, TextureOptions, pos2, vec2};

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
        let mutation =
            || std::iter::from_fn(|| bridge.pop_request()).find(|request| request.is_mutation);
        click(&mut app, field + vec2(80., 0.));
        assert!(mutation().is_none());
        click(&mut app, field);
        let request = mutation().expect("checkbox click");
        assert_eq!(request.tool, "property_set");
        assert_eq!(
            request.arguments,
            json!({"targetId":"CapsuleCollider","propertyPath":"m_IsTrigger","value":true})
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
    );
    let stride = width * 4;
    assert!(stride.is_multiple_of(wgpu::COPY_BYTES_PER_ROW_ALIGNMENT));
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
    image::save_buffer(
        path,
        &buffer.slice(..).get_mapped_range().unwrap(),
        width,
        height,
        image::ColorType::Rgba8,
    )
    .unwrap();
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
            let req = std::iter::from_fn(|| app.bridge.pop_request()).find(|q| q.is_mutation);
            if row == 3 {
                assert!(req.is_none());
            } else {
                let req = req.unwrap();
                assert_eq!(req.tool, "_editor_gui_inspector");
                assert_eq!(
                    req.arguments,
                    json!({"targetId":"PlayerMovement","events":[{"controlId":"run","kind":"change","value":true}]})
                );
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
    let req = app.bridge.pop_request().expect("toggle scene");
    assert_eq!(
        req.arguments,
        json!({"setEnabled":[{"path":"Assets/Scenes/Main.unity","enabled":false}]})
    );
    interact_at(&mut app, label_rect(&out, "iOS").center());
    let out = stable_frame(&mut app);
    interact_at(
        &mut app,
        label_rect(&out, "TOUCH").right_center() + vec2(5., 0.),
    );
    type_and_commit(&mut app, ";DEBUG");
    let req = app.bridge.pop_request().expect("change target setting");
    assert_eq!(
        req.arguments,
        json!({"buildTarget":"iOS","scriptingDefineSymbols":"TOUCH;DEBUG"})
    );
    assert!(app.bridge.pop_request().is_none());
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
    let req = app.bridge.pop_request().unwrap();
    assert_eq!(
        req.arguments,
        json!({"section":"asset","assetName":"AudioManager"})
    );
    assert!(app.bridge.pop_request().is_none());
    for key in ["AudioManager", "TimeManager"] {
        let data = if key == "AudioManager" {
            json!({"properties":[{"propertyPath":"m_Volume","propertyType":"Float","value":1}]})
        } else {
            json!({})
        };
        app.apply_response(GuiToolResponse {
            tool: req.tool.clone(),
            tag: RequestTag::SettingsPage(key),
            output: ToolOutput::Json(data),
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
    let req = app.bridge.pop_request().expect("volume edit");
    assert_eq!(req.tool, "project_settings_set");
    assert_eq!(
        req.arguments,
        json!({"section":"asset","assetName":"AudioManager","propertyPath":"m_Volume","value":0.5})
    );
    assert!(app.bridge.pop_request().is_none());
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
    assert!(!std::iter::from_fn(|| app.bridge.pop_request()).any(|q| q.is_mutation));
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
    let read = app.bridge.pop_request().unwrap();
    assert_eq!(read.tool, "animator_controller_inspect");
    assert_eq!(read.arguments["path"], "Assets/Movement.controller");
    app.bridge.invalidate_editors("project_settings_set");
    app.refresh_changed_editors();
    assert!(app.state.settings_dirty);
    assert!(app.bridge.pop_request().is_none());
    app.state.settings_dirty = false;
    app.bridge.invalidate_editors("undo");
    app.refresh_changed_editors();
    assert!(app.state.settings_dirty);
    assert!(matches!(
        app.bridge.pop_request().unwrap().tag,
        RequestTag::AnimatorController { .. }
    ));
}

#[test]
fn script_order_reads_late_entries_and_commits_the_selected_path() {
    use crate::state::ProjectSettingsSection;
    let mut app = profile_fixture(EditorTab::ProjectSettings);
    app.state.settings_active_section = ProjectSettingsSection::ScriptExecutionOrder;
    stable_frame(&mut app);
    let req = app.bridge.pop_request().unwrap();
    assert_eq!(req.arguments, json!({"section":"scriptOrder"}));
    assert!(app.bridge.pop_request().is_none());
    let mut rows: Vec<_> = (0..120)
        .map(|i| json!({"path":format!("Assets/Script{i}.cs"),"order":0}))
        .collect();
    rows.push(json!({"path":"Assets/Gameplay/Script0.cs","order":-45}));
    app.apply_response(GuiToolResponse {
        tool: req.tool,
        tag: req.tag,
        output: ToolOutput::Json(json!({"scriptOrder":rows})),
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
    let edit = app.bridge.pop_request().unwrap();
    assert_eq!(edit.tool, "project_settings_set");
    assert_eq!(
        edit.arguments,
        json!({"section":"scriptOrder","values":{"path":"Assets/Gameplay/Script0.cs","order":-176}})
    );
    assert!(app.bridge.pop_request().is_none());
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

    // Calling sync_from_shared_and_bridge(false) (as viewport_routing does before Frame 1 /
    // when macOS Metal surface is occluded) immediately enqueues initial hierarchy & asset loads
    // and populates active_scene_label() from StatusSnapshot before SceneTree arrives.
    app.sync_from_shared_and_bridge(false);
    assert_eq!(app.state.active_scene_label(), "DemoScene*");

    let mut initial_tools = Vec::new();
    while let Some(req) = bridge.pop_request() {
        initial_tools.push(req.tool);
    }
    assert!(initial_tools.contains(&"scene_hierarchy".to_string()));
    assert!(initial_tools.contains(&"asset_list".to_string()));

    // Inspector-only revision (e.g. transform_set / property_set) refreshes Inspector without
    // triggering a full scene_hierarchy JSON dump.
    bridge.shared().update_snapshot(|snap| {
        snap.active_selection_id = Some("go:1".into());
        snap.selected_ids = vec!["go:1".into()];
    });
    app.state.hierarchy_dirty = false;
    app.sync_from_shared_and_bridge(false);
    while bridge.pop_request().is_some() {}

    app.state.hierarchy_dirty = false;
    app.state.inspector_dirty = false;
    bridge.bump_inspector_revision();
    app.sync_from_shared_and_bridge(false);
    let mut after_insp = Vec::new();
    while let Some(req) = bridge.pop_request() {
        after_insp.push(req.tool);
    }
    assert!(after_insp.contains(&"transform_get".to_string()));
    assert!(!after_insp.contains(&"scene_hierarchy".to_string()));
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
        .pop_request()
        .expect("project_settings_get for editor");
    assert_eq!(req.tool, "project_settings_get");
    assert_eq!(req.arguments, json!({ "section": "editor" }));
    assert!(app.bridge.pop_request().is_none());

    // Omitted playModeRamCache must default to OFF (false) and remain clickable when Override Reloads is OFF.
    app.apply_response(GuiToolResponse {
        tool: req.tool,
        tag: req.tag,
        output: ToolOutput::Json(json!({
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

    let set_on = app.bridge.pop_request().expect("toggle RAM cache ON");
    assert_eq!(set_on.tool, "project_settings_set");
    assert!(set_on.is_mutation);
    assert_eq!(
        set_on.arguments,
        json!({ "section": "editor", "values": { "playModeRamCache": true } })
    );
    assert!(app.bridge.pop_request().is_none());

    // SettingsWritten("editor") updates live state immediately without re-fetching.
    app.apply_response(GuiToolResponse {
        tool: set_on.tool,
        tag: set_on.tag,
        output: ToolOutput::Json(json!({
            "editor": {
                "enterPlayModeOptionsEnabled": false,
                "enterPlayModeOptions": "None",
                "enterPlayModeOptionsValue": 0,
                "playModeRamCache": true
            }
        })),
    });
    let out = stable_frame(&mut app);
    assert!(
        app.bridge.pop_request().is_none(),
        "SettingsWritten(editor) should update live page data without refetching"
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
    let set_off = app.bridge.pop_request().expect("toggle RAM cache OFF");
    assert_eq!(set_off.tool, "project_settings_set");
    assert!(set_off.is_mutation);
    assert_eq!(
        set_off.arguments,
        json!({ "section": "editor", "values": { "playModeRamCache": false } })
    );
    app.apply_response(GuiToolResponse {
        tool: set_off.tool,
        tag: set_off.tag,
        output: ToolOutput::Json(json!({
            "editor": {
                "enterPlayModeOptionsEnabled": false,
                "enterPlayModeOptions": "None",
                "enterPlayModeOptionsValue": 0,
                "playModeRamCache": false
            }
        })),
    });
    let out = stable_frame(&mut app);
    assert!(app.bridge.pop_request().is_none());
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
    assert!(app.bridge.pop_request().is_none());
}
