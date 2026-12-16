//! Drive real panel widgets with pointer input and inspect their typed bridge traffic.
use super::*;
use crate::panels::physics_occlusion_windows::*;

type Panel = fn(&mut egui::Ui, &mut EditorState, &EditorBridge);

struct Dock {
    app: EditorApp,
    show: Panel,
    width: f32,
    scale: u32,
}

impl Dock {
    fn new(show: Panel, width: f32, scale: u32) -> Self {
        Self {
            app: fixture(),
            show,
            width,
            scale,
        }
    }

    fn draw(&mut self, events: Vec<egui::Event>) -> egui::FullOutput {
        let mut raw = input(self.scale);
        raw.screen_rect = Some(Rect::from_min_size(
            egui::Pos2::ZERO,
            vec2(self.width, 900.),
        ));
        raw.events = events;
        let app = &mut self.app;
        app.ctx.run_ui(raw, |ui| {
            egui::CentralPanel::default()
                .frame(egui::Frame::NONE.fill(app.state.theme.panel))
                .show(ui, |ui| {
                    (self.show)(ui, &mut app.state, &app.bridge);
                });
        })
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

    fn capture(&mut self, name: &str, out: egui::FullOutput) {
        if let Some(dir) = std::env::var_os("UNBOUND_PANEL_CAPTURES") {
            capture(
                &mut self.app,
                out,
                self.width as u32 * self.scale,
                900 * self.scale,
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
