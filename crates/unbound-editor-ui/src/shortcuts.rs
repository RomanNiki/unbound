//! Central Unity 6000.0 keyboard shortcut manager (macOS `Cmd` vs Linux/Windows `Ctrl`).
//!
//! Never fires single-key scene/tool shortcuts while the user is typing in any text field or
//! holding RMB for Scene camera flythrough.

use crate::state::EditorTool;
use egui::{Context, Key};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ShortcutAction {
    SetTool(EditorTool),
    TogglePivotMode,
    TogglePivotSpace,
    FrameSelected,
    ToggleLockToSelected,
    Undo,
    Redo,
    SaveScene,
    CopySelected,
    CutSelected,
    PasteSelected,
    DuplicateSelected,
    DeleteSelected,
    RenameSelected,
    CreateEmpty,
    ToggleIsolateSelected,
    TogglePlay,
    TogglePause,
    StepFrame,
    MaximizeHoveredTab,
    OpenQuickSearch,
    OpenPrefabInContext,
    ToggleSceneOverlays,
}

/// Evaluates Unity 6000.0 editor shortcuts for the current frame.
/// When `game_owns_input` is true (Play Mode with Game View focused), single-key scene/tool
/// shortcuts and Delete/Backspace/F2 are suppressed so gameplay receives WASD/Q/E/R/T/F/Space cleanly.
pub fn collect_shortcuts(
    ctx: &Context,
    rmb_held: bool,
    hierarchy_focused: bool,
    game_owns_input: bool,
) -> Vec<ShortcutAction> {
    let mut actions = Vec::new();
    let wants_text = ctx.egui_wants_keyboard_input();

    ctx.input(|i| {
        for ev in &i.events {
            let egui::Event::Key {
                key,
                pressed: true,
                repeat: false,
                modifiers,
                ..
            } = ev
            else {
                continue;
            };

            let cmd = modifiers.command; // Cmd on macOS, Ctrl on Linux/Windows
            let shift = modifiers.shift;
            let alt = modifiers.alt;
            let ctrl = modifiers.ctrl;

            // Global chord shortcuts (always available, including during Play Mode)
            if cmd && !shift && !alt && *key == Key::K {
                actions.push(ShortcutAction::OpenQuickSearch);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::S && !game_owns_input {
                actions.push(ShortcutAction::SaveScene);
                continue;
            }
            if cmd && alt && !shift && *key == Key::P {
                actions.push(ShortcutAction::StepFrame);
                continue;
            }
            if cmd && shift && !alt && *key == Key::P {
                actions.push(ShortcutAction::TogglePause);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::P {
                actions.push(ShortcutAction::TogglePlay);
                continue;
            }
            if shift && !cmd && !alt && !wants_text && !game_owns_input && *key == Key::Space {
                actions.push(ShortcutAction::MaximizeHoveredTab);
                continue;
            }

            if wants_text || game_owns_input {
                continue;
            }

            // Undo / Redo: Cmd/Ctrl+Z, Cmd/Ctrl+Shift+Z, Ctrl+Y
            if cmd && shift && !alt && *key == Key::Z {
                actions.push(ShortcutAction::Redo);
                continue;
            }
            if (ctrl || cmd) && !shift && !alt && *key == Key::Y {
                actions.push(ShortcutAction::Redo);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::Z {
                actions.push(ShortcutAction::Undo);
                continue;
            }

            // Scene object editing chords
            if cmd && shift && !alt && *key == Key::N {
                actions.push(ShortcutAction::CreateEmpty);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::C {
                actions.push(ShortcutAction::CopySelected);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::X {
                actions.push(ShortcutAction::CutSelected);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::V {
                actions.push(ShortcutAction::PasteSelected);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::D {
                actions.push(ShortcutAction::DuplicateSelected);
                continue;
            }
            if *key == Key::Delete || (cfg!(target_os = "macos") && cmd && *key == Key::Backspace) {
                actions.push(ShortcutAction::DeleteSelected);
                continue;
            }
            if *key == Key::F2
                || (cfg!(target_os = "macos")
                    && hierarchy_focused
                    && !cmd
                    && !shift
                    && !alt
                    && *key == Key::Enter)
            {
                actions.push(ShortcutAction::RenameSelected);
                continue;
            }

            // Single-key Scene/Tool shortcuts are suppressed while RMB flythrough is active or modifiers are held.
            if rmb_held || cmd || alt || ctrl {
                continue;
            }

            if shift && *key == Key::F {
                actions.push(ShortcutAction::ToggleLockToSelected);
                continue;
            }
            if shift && *key == Key::H {
                actions.push(ShortcutAction::ToggleIsolateSelected);
                continue;
            }
            if shift {
                continue;
            }

            match key {
                Key::Q => actions.push(ShortcutAction::SetTool(EditorTool::View)),
                Key::W => actions.push(ShortcutAction::SetTool(EditorTool::Move)),
                Key::E => actions.push(ShortcutAction::SetTool(EditorTool::Rotate)),
                Key::R => actions.push(ShortcutAction::SetTool(EditorTool::Scale)),
                Key::T => actions.push(ShortcutAction::SetTool(EditorTool::Rect)),
                Key::Y => actions.push(ShortcutAction::SetTool(EditorTool::Transform)),
                Key::Z => actions.push(ShortcutAction::TogglePivotMode),
                Key::X => actions.push(ShortcutAction::TogglePivotSpace),
                Key::F => actions.push(ShortcutAction::FrameSelected),
                Key::P => actions.push(ShortcutAction::OpenPrefabInContext),
                Key::Backtick => actions.push(ShortcutAction::ToggleSceneOverlays),
                _ => {}
            }
        }
    });

    actions
}

/// Human-readable primary modifier prefix (`Cmd` on macOS, `Ctrl` elsewhere).
pub const fn cmd_label() -> &'static str {
    if cfg!(target_os = "macos") {
        "Cmd"
    } else {
        "Ctrl"
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn shortcuts_suppressed_during_rmb_flythrough() {
        let ctx = Context::default();
        let mut raw = egui::RawInput::default();
        raw.events.push(egui::Event::Key {
            key: Key::W,
            physical_key: Some(Key::W),
            pressed: true,
            repeat: false,
            modifiers: egui::Modifiers::NONE,
        });
        ctx.begin_pass(raw);
        let during_fly = collect_shortcuts(&ctx, true, false, false);
        let during_play = collect_shortcuts(&ctx, false, false, true);
        let idle = collect_shortcuts(&ctx, false, false, false);
        let mut out = ctx.end_pass();
        out.textures_delta.clear();

        assert!(during_fly.is_empty());
        assert!(during_play.is_empty());
        assert_eq!(idle, vec![ShortcutAction::SetTool(EditorTool::Move)]);
    }

    #[test]
    fn shortcuts_map_play_pause_step_and_search() {
        let ctx = Context::default();
        let mut raw = egui::RawInput::default();
        raw.events.push(egui::Event::Key {
            key: Key::K,
            physical_key: Some(Key::K),
            pressed: true,
            repeat: false,
            modifiers: egui::Modifiers::COMMAND,
        });
        raw.events.push(egui::Event::Key {
            key: Key::P,
            physical_key: Some(Key::P),
            pressed: true,
            repeat: false,
            modifiers: egui::Modifiers::COMMAND,
        });
        ctx.begin_pass(raw);
        let actions = collect_shortcuts(&ctx, false, false, true);
        let mut out = ctx.end_pass();
        out.textures_delta.clear();
        assert_eq!(
            actions,
            vec![ShortcutAction::OpenQuickSearch, ShortcutAction::TogglePlay]
        );
    }

    #[test]
    fn shortcuts_map_clipboard_and_isolation_chords() {
        let ctx = Context::default();
        let mut raw = egui::RawInput::default();
        for (key, modifiers) in [
            (Key::C, egui::Modifiers::COMMAND),
            (Key::X, egui::Modifiers::COMMAND),
            (Key::V, egui::Modifiers::COMMAND),
            (Key::D, egui::Modifiers::COMMAND),
            (Key::H, egui::Modifiers::SHIFT),
        ] {
            raw.events.push(egui::Event::Key {
                key,
                physical_key: Some(key),
                pressed: true,
                repeat: false,
                modifiers,
            });
        }
        ctx.begin_pass(raw);
        let actions = collect_shortcuts(&ctx, false, true, false);
        let during_play = collect_shortcuts(&ctx, false, true, true);
        let mut out = ctx.end_pass();
        out.textures_delta.clear();
        assert_eq!(
            actions,
            vec![
                ShortcutAction::CopySelected,
                ShortcutAction::CutSelected,
                ShortcutAction::PasteSelected,
                ShortcutAction::DuplicateSelected,
                ShortcutAction::ToggleIsolateSelected,
            ]
        );
        assert!(during_play.is_empty());
    }
}
