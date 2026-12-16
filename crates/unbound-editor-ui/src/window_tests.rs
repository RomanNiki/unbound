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
    d.click("Missing script");
    assert!(matches!(d.command(),NativeGuiCommand::EditorSelectionSet{ids,..} if ids==["Player"]));
    assert!(
        matches!(d.command(),NativeGuiCommand::EditorCameraFocus{target_id:Some(id)} if id=="Player")
    );
}
