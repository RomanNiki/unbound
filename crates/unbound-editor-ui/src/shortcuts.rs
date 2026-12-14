//! Central Unity 6000.0 keyboard shortcut manager (macOS `Cmd` vs Linux/Windows `Ctrl`)
//! plus dynamic `[MenuItem]` shortcut chord decoding and dispatch.
//!
//! Never fires single-key scene/tool shortcuts while the user is typing in any text field,
//! holding RMB for Scene camera flythrough, or when Play Mode Game View captures keyboard input.

use crate::state::{DynamicMenuItem, EditorTool};
use egui::{Context, Key};
use unbound_runtime::editor_gui_ffi::{
    MENU_MOD_ALT, MENU_MOD_COMMAND, MENU_MOD_CTRL, MENU_MOD_SHIFT,
};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ShortcutAction {
    // Tools & Scene View
    SetTool(EditorTool),
    TogglePivotMode,
    TogglePivotSpace,
    Toggle2DMode,
    ToggleSceneOverlays,
    FrameSelected,
    ToggleLockToSelected,
    AlignWithView,
    MoveToView,
    ToggleGridSnapping,
    DecreaseGridSize,
    IncreaseGridSize,
    PushGridToSelected,
    ResetGrid,

    // Selection & Edit
    Undo,
    Redo,
    CopySelected,
    CutSelected,
    PasteSelected,
    DuplicateSelected,
    DeleteSelected,
    SelectAll,
    DeselectAll,
    RenameSelected,
    ToggleActiveSelf,
    CreateEmpty,
    CreateEmptyChild,

    // Scene Visibility & Picking
    ToggleVisibilitySelected,
    ToggleIsolateSelected,
    TogglePickingSelected,

    // Scene, Prefab & Assets
    SaveScene,
    SaveSceneAs,
    NewScene,
    OpenScene,
    OpenPrefabInContext,
    ExitPrefabStage,
    RefreshAssets,

    // Play Mode
    TogglePlay,
    TogglePause,
    StepFrame,

    // Windows & UI
    MaximizeHoveredTab,
    OpenQuickSearch,
    FocusScene,
    FocusGame,
    FocusInspector,
    FocusHierarchy,
    FocusProject,
    FocusConsole,
    NextWindow,
    PreviousWindow,

    // Dynamic `[MenuItem]` index into `EditorState::dynamic_menus`
    ExecuteDynamicMenu(usize),
}

/// Evaluates Unity 6000.0 editor shortcuts for the current frame, appending into `out`
/// (zero heap allocations when reusing a scratch `Vec`).
///
/// When `game_owns_input` is true (Play Mode with Game View focused), editing, navigation,
/// and single-key scene/tool shortcuts are suppressed so gameplay receives WASD/Q/E/R/T/F/Space cleanly.
pub fn collect_shortcuts_into(
    ctx: &Context,
    rmb_held: bool,
    hierarchy_focused: bool,
    game_owns_input: bool,
    dynamic_menus: &[DynamicMenuItem],
    out: &mut Vec<ShortcutAction>,
) {
    out.clear();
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
                out.push(ShortcutAction::OpenQuickSearch);
                continue;
            }
            if cmd && alt && !shift && *key == Key::P {
                out.push(ShortcutAction::StepFrame);
                continue;
            }
            if cmd && shift && !alt && *key == Key::P {
                out.push(ShortcutAction::TogglePause);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::P {
                out.push(ShortcutAction::TogglePlay);
                continue;
            }

            // Everything below is suppressed while typing in any text widget or while Game View
            // owns keyboard input in Play Mode.
            if wants_text || game_owns_input {
                continue;
            }

            if shift && !cmd && !alt && !ctrl && *key == Key::Space {
                out.push(ShortcutAction::MaximizeHoveredTab);
                continue;
            }

            // Scene & Asset chords
            if cmd && shift && !alt && *key == Key::S {
                out.push(ShortcutAction::SaveSceneAs);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::S {
                out.push(ShortcutAction::SaveScene);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::N {
                out.push(ShortcutAction::NewScene);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::O {
                out.push(ShortcutAction::OpenScene);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::R {
                out.push(ShortcutAction::RefreshAssets);
                continue;
            }

            // Scene Camera alignment chords
            if cmd && shift && !alt && *key == Key::F {
                out.push(ShortcutAction::AlignWithView);
                continue;
            }
            if cmd && alt && !shift && *key == Key::F {
                out.push(ShortcutAction::MoveToView);
                continue;
            }

            // Window focus & cycling chords
            if cmd && !shift && !alt {
                match key {
                    Key::Num1 => {
                        out.push(ShortcutAction::FocusScene);
                        continue;
                    }
                    Key::Num2 => {
                        out.push(ShortcutAction::FocusGame);
                        continue;
                    }
                    Key::Num3 => {
                        out.push(ShortcutAction::FocusInspector);
                        continue;
                    }
                    Key::Num4 => {
                        out.push(ShortcutAction::FocusHierarchy);
                        continue;
                    }
                    Key::Num5 => {
                        out.push(ShortcutAction::FocusProject);
                        continue;
                    }
                    _ => {}
                }
            }
            if cmd && shift && !alt && *key == Key::C {
                out.push(ShortcutAction::FocusConsole);
                continue;
            }
            // Unity uses physical Ctrl+Tab / Ctrl+Shift+Tab for window cycling on macOS too
            // (Cmd+Tab is reserved by the OS app switcher).
            let tab_mod = if cfg!(target_os = "macos") {
                ctrl && !cmd
            } else {
                cmd || ctrl
            };
            if tab_mod && !shift && !alt && *key == Key::Tab {
                out.push(ShortcutAction::NextWindow);
                continue;
            }
            if tab_mod && shift && !alt && *key == Key::Tab {
                out.push(ShortcutAction::PreviousWindow);
                continue;
            }

            // Undo / Redo: Cmd/Ctrl+Z, Cmd/Ctrl+Shift+Z, Ctrl+Y
            if cmd && shift && !alt && *key == Key::Z {
                out.push(ShortcutAction::Redo);
                continue;
            }
            if (ctrl || cmd) && !shift && !alt && *key == Key::Y {
                out.push(ShortcutAction::Redo);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::Z {
                out.push(ShortcutAction::Undo);
                continue;
            }

            // Scene object editing chords
            if cmd && shift && !alt && *key == Key::N {
                out.push(ShortcutAction::CreateEmpty);
                continue;
            }
            if alt && shift && !cmd && !ctrl && *key == Key::N {
                out.push(ShortcutAction::CreateEmptyChild);
                continue;
            }
            if alt && shift && !cmd && !ctrl && *key == Key::A {
                out.push(ShortcutAction::ToggleActiveSelf);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::A {
                out.push(ShortcutAction::SelectAll);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::C {
                out.push(ShortcutAction::CopySelected);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::X {
                out.push(ShortcutAction::CutSelected);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::V {
                out.push(ShortcutAction::PasteSelected);
                continue;
            }
            if cmd && !shift && !alt && *key == Key::D {
                out.push(ShortcutAction::DuplicateSelected);
                continue;
            }
            if (!cmd && !shift && !alt && !ctrl && *key == Key::Delete)
                || (cfg!(target_os = "macos")
                    && cmd
                    && !shift
                    && !alt
                    && !ctrl
                    && *key == Key::Backspace)
            {
                out.push(ShortcutAction::DeleteSelected);
                continue;
            }
            if (!cmd && !shift && !alt && !ctrl && *key == Key::F2)
                || (cfg!(target_os = "macos")
                    && hierarchy_focused
                    && !cmd
                    && !shift
                    && !alt
                    && !ctrl
                    && *key == Key::Enter)
            {
                out.push(ShortcutAction::RenameSelected);
                continue;
            }
            if *key == Key::Escape && !cmd && !shift && !alt && !ctrl {
                out.push(ShortcutAction::ExitPrefabStage);
                continue;
            }

            // Check modified dynamic `[MenuItem]` shortcuts (%, #, &, ^) before falling into
            // single-key suppression.
            if (cmd || alt || ctrl)
                && let Some(idx) = find_matching_dynamic_menu(dynamic_menus, *key, *modifiers)
            {
                out.push(ShortcutAction::ExecuteDynamicMenu(idx));
                continue;
            }

            // Single-key and Shift-only Scene/Tool shortcuts are suppressed while RMB flythrough
            // is active or Cmd/Alt/Ctrl modifiers are held.
            if rmb_held || cmd || alt || ctrl {
                continue;
            }

            if shift {
                match key {
                    Key::F => {
                        out.push(ShortcutAction::ToggleLockToSelected);
                        continue;
                    }
                    Key::H => {
                        out.push(ShortcutAction::ToggleIsolateSelected);
                        continue;
                    }
                    Key::D => {
                        out.push(ShortcutAction::DeselectAll);
                        continue;
                    }
                    Key::OpenBracket | Key::OpenCurlyBracket => {
                        out.push(ShortcutAction::PushGridToSelected);
                        continue;
                    }
                    Key::CloseBracket | Key::CloseCurlyBracket => {
                        out.push(ShortcutAction::ResetGrid);
                        continue;
                    }
                    _ => {}
                }
                if let Some(idx) = find_matching_dynamic_menu(dynamic_menus, *key, *modifiers) {
                    out.push(ShortcutAction::ExecuteDynamicMenu(idx));
                }
                continue;
            }

            // Some platforms emit `OpenCurlyBracket`/`CloseCurlyBracket` for Shift+[ / Shift+]
            // with the shift modifier already folded into the key variant.
            if *key == Key::OpenCurlyBracket {
                out.push(ShortcutAction::PushGridToSelected);
                continue;
            }
            if *key == Key::CloseCurlyBracket {
                out.push(ShortcutAction::ResetGrid);
                continue;
            }

            let matched_builtin = match key {
                Key::Q => Some(ShortcutAction::SetTool(EditorTool::View)),
                Key::W => Some(ShortcutAction::SetTool(EditorTool::Move)),
                Key::E => Some(ShortcutAction::SetTool(EditorTool::Rotate)),
                Key::R => Some(ShortcutAction::SetTool(EditorTool::Scale)),
                Key::T => Some(ShortcutAction::SetTool(EditorTool::Rect)),
                Key::Y => Some(ShortcutAction::SetTool(EditorTool::Transform)),
                Key::Z => Some(ShortcutAction::TogglePivotMode),
                Key::X => Some(ShortcutAction::TogglePivotSpace),
                Key::Num2 => Some(ShortcutAction::Toggle2DMode),
                Key::F => Some(ShortcutAction::FrameSelected),
                Key::P => Some(ShortcutAction::OpenPrefabInContext),
                Key::Backtick => Some(ShortcutAction::ToggleSceneOverlays),
                Key::Backslash => Some(ShortcutAction::ToggleGridSnapping),
                Key::OpenBracket => Some(ShortcutAction::DecreaseGridSize),
                Key::CloseBracket => Some(ShortcutAction::IncreaseGridSize),
                Key::H => Some(ShortcutAction::ToggleVisibilitySelected),
                Key::L => Some(ShortcutAction::TogglePickingSelected),
                _ => None,
            };
            if let Some(action) = matched_builtin {
                out.push(action);
                continue;
            }

            // Unmodified single-key dynamic `[MenuItem]` shortcuts (`_g`, `_F5`, etc.)
            if let Some(idx) = find_matching_dynamic_menu(dynamic_menus, *key, *modifiers) {
                out.push(ShortcutAction::ExecuteDynamicMenu(idx));
            }
        }
    });
}

/// Convenience wrapper returning a newly allocated `Vec<ShortcutAction>` (used by tests).
pub fn collect_shortcuts(
    ctx: &Context,
    rmb_held: bool,
    hierarchy_focused: bool,
    game_owns_input: bool,
) -> Vec<ShortcutAction> {
    collect_shortcuts_with_menus(ctx, rmb_held, hierarchy_focused, game_owns_input, &[])
}

/// Evaluates shortcuts including dynamic `[MenuItem]` chords.
pub fn collect_shortcuts_with_menus(
    ctx: &Context,
    rmb_held: bool,
    hierarchy_focused: bool,
    game_owns_input: bool,
    dynamic_menus: &[DynamicMenuItem],
) -> Vec<ShortcutAction> {
    let mut out = Vec::new();
    collect_shortcuts_into(
        ctx,
        rmb_held,
        hierarchy_focused,
        game_owns_input,
        dynamic_menus,
        &mut out,
    );
    out
}

/// Finds the first enabled non-builtin dynamic `[MenuItem]` whose parsed shortcut chord matches
/// `(key, modifiers)`.
fn find_matching_dynamic_menu(
    dynamic_menus: &[DynamicMenuItem],
    key: Key,
    modifiers: egui::Modifiers,
) -> Option<usize> {
    for (idx, item) in dynamic_menus.iter().enumerate() {
        if item.is_builtin || !item.enabled || item.shortcut_key == 0 {
            continue;
        }
        if menu_chord_matches(item.shortcut_modifiers, item.shortcut_key, key, modifiers) {
            return Some(idx);
        }
    }
    None
}

/// Checks whether a parsed binary `[MenuItem]` shortcut chord matches an `egui` key event.
pub fn menu_chord_matches(
    shortcut_modifiers: u8,
    shortcut_key: u16,
    key: Key,
    modifiers: egui::Modifiers,
) -> bool {
    let Some(expected_key) = menu_key_to_egui(shortcut_key) else {
        return false;
    };
    if key != expected_key {
        return false;
    }
    let want_cmd = (shortcut_modifiers & MENU_MOD_COMMAND) != 0;
    let want_shift = (shortcut_modifiers & MENU_MOD_SHIFT) != 0;
    let want_alt = (shortcut_modifiers & MENU_MOD_ALT) != 0;
    let want_ctrl = (shortcut_modifiers & MENU_MOD_CTRL) != 0;

    if modifiers.shift != want_shift || modifiers.alt != want_alt {
        return false;
    }
    if cfg!(target_os = "macos") {
        // On macOS, `%` maps to Cmd (`modifiers.command` / `mac_cmd`) and `^` maps to Ctrl.
        modifiers.command == want_cmd && modifiers.ctrl == want_ctrl
    } else {
        // On Linux/Windows, both `%` and `^` map to Ctrl (`modifiers.command` / `modifiers.ctrl`).
        let want_primary = want_cmd || want_ctrl;
        (modifiers.command || modifiers.ctrl) == want_primary
    }
}

/// Maps the stable binary key code emitted by `Menu.TryParseMenuShortcut` into an `egui::Key`.
pub const fn menu_key_to_egui(code: u16) -> Option<Key> {
    match code {
        1 => Some(Key::A),
        2 => Some(Key::B),
        3 => Some(Key::C),
        4 => Some(Key::D),
        5 => Some(Key::E),
        6 => Some(Key::F),
        7 => Some(Key::G),
        8 => Some(Key::H),
        9 => Some(Key::I),
        10 => Some(Key::J),
        11 => Some(Key::K),
        12 => Some(Key::L),
        13 => Some(Key::M),
        14 => Some(Key::N),
        15 => Some(Key::O),
        16 => Some(Key::P),
        17 => Some(Key::Q),
        18 => Some(Key::R),
        19 => Some(Key::S),
        20 => Some(Key::T),
        21 => Some(Key::U),
        22 => Some(Key::V),
        23 => Some(Key::W),
        24 => Some(Key::X),
        25 => Some(Key::Y),
        26 => Some(Key::Z),
        30 => Some(Key::Num0),
        31 => Some(Key::Num1),
        32 => Some(Key::Num2),
        33 => Some(Key::Num3),
        34 => Some(Key::Num4),
        35 => Some(Key::Num5),
        36 => Some(Key::Num6),
        37 => Some(Key::Num7),
        38 => Some(Key::Num8),
        39 => Some(Key::Num9),
        41 => Some(Key::F1),
        42 => Some(Key::F2),
        43 => Some(Key::F3),
        44 => Some(Key::F4),
        45 => Some(Key::F5),
        46 => Some(Key::F6),
        47 => Some(Key::F7),
        48 => Some(Key::F8),
        49 => Some(Key::F9),
        50 => Some(Key::F10),
        51 => Some(Key::F11),
        52 => Some(Key::F12),
        60 => Some(Key::ArrowLeft),
        61 => Some(Key::ArrowRight),
        62 => Some(Key::ArrowUp),
        63 => Some(Key::ArrowDown),
        64 => Some(Key::Home),
        65 => Some(Key::End),
        66 => Some(Key::PageUp),
        67 => Some(Key::PageDown),
        68 => Some(Key::Insert),
        69 => Some(Key::Delete),
        70 => Some(Key::Tab),
        71 => Some(Key::Space),
        72 => Some(Key::Backspace),
        73 => Some(Key::Enter),
        74 => Some(Key::Escape),
        80 => Some(Key::Minus),
        81 => Some(Key::Equals),
        82 => Some(Key::OpenBracket),
        83 => Some(Key::CloseBracket),
        84 => Some(Key::Backslash),
        85 => Some(Key::Semicolon),
        86 => Some(Key::Quote),
        87 => Some(Key::Comma),
        88 => Some(Key::Period),
        89 => Some(Key::Slash),
        90 => Some(Key::Backtick),
        _ => None,
    }
}

/// Formats a parsed binary `[MenuItem]` shortcut chord for right-aligned menu display
/// (e.g. `"Ctrl+Shift+K"` on Linux/Windows, `"Cmd+Shift+K"` on macOS, `"G"` for `_g`).
pub fn format_menu_shortcut_chord(modifiers: u8, key_code: u16) -> String {
    let Some(key_name) = menu_key_display_name(key_code) else {
        return String::new();
    };
    let mut out = String::with_capacity(24);
    let has_cmd = (modifiers & MENU_MOD_COMMAND) != 0;
    let has_ctrl = (modifiers & MENU_MOD_CTRL) != 0;
    let has_alt = (modifiers & MENU_MOD_ALT) != 0;
    let has_shift = (modifiers & MENU_MOD_SHIFT) != 0;

    if cfg!(target_os = "macos") {
        if has_ctrl {
            out.push_str("Ctrl+");
        }
        if has_alt {
            out.push_str("Option+");
        }
        if has_shift {
            out.push_str("Shift+");
        }
        if has_cmd {
            out.push_str("Cmd+");
        }
    } else {
        if has_cmd || has_ctrl {
            out.push_str("Ctrl+");
        }
        if has_alt {
            out.push_str("Alt+");
        }
        if has_shift {
            out.push_str("Shift+");
        }
    }
    out.push_str(key_name);
    out
}

/// Rust-side mirror of `Menu.TryParseMenuShortcut` for parsing Unity `[MenuItem]` trailing
/// shortcut tokens (`%`, `#`, `&`, `^`, `_`, plus letters/digits/F1..F12/named keys).
pub fn parse_menu_shortcut_token(raw_hotkey: &str) -> Option<(u8, u16)> {
    let token = raw_hotkey.trim();
    if token.is_empty() {
        return None;
    }
    let bytes = token.as_bytes();
    let mut i = 0;
    let mut modifiers = 0u8;
    let mut saw_prefix = false;
    while i < bytes.len() {
        match bytes[i] {
            b'%' => {
                modifiers |= MENU_MOD_COMMAND;
                saw_prefix = true;
                i += 1;
            }
            b'#' => {
                modifiers |= MENU_MOD_SHIFT;
                saw_prefix = true;
                i += 1;
            }
            b'&' => {
                modifiers |= MENU_MOD_ALT;
                saw_prefix = true;
                i += 1;
            }
            b'^' => {
                modifiers |= MENU_MOD_CTRL;
                saw_prefix = true;
                i += 1;
            }
            b'_' => {
                saw_prefix = true;
                i += 1;
            }
            _ => break,
        }
    }
    if !saw_prefix || i >= token.len() {
        return None;
    }
    let key_part = &token[i..];
    let key_code = if key_part.len() == 1 {
        let ch = key_part.as_bytes()[0];
        match ch {
            b'a'..=b'z' => u16::from(ch - b'a') + 1,
            b'A'..=b'Z' => u16::from(ch - b'A') + 1,
            b'0'..=b'9' => u16::from(ch - b'0') + 30,
            b'-' => 80,
            b'=' => 81,
            b'[' => 82,
            b']' => 83,
            b'\\' => 84,
            b';' => 85,
            b'\'' => 86,
            b',' => 87,
            b'.' => 88,
            b'/' => 89,
            b'`' => 90,
            _ => return None,
        }
    } else {
        let upper = key_part.to_ascii_uppercase();
        if let Some(rest) = upper.strip_prefix('F')
            && let Ok(n) = rest.parse::<u16>()
            && (1..=12).contains(&n)
        {
            40 + n
        } else {
            match upper.as_str() {
                "LEFT" => 60,
                "RIGHT" => 61,
                "UP" => 62,
                "DOWN" => 63,
                "HOME" => 64,
                "END" => 65,
                "PGUP" | "PAGEUP" => 66,
                "PGDN" | "PAGEDOWN" => 67,
                "INS" | "INSERT" => 68,
                "DEL" | "DELETE" => 69,
                "TAB" => 70,
                "SPACE" => 71,
                "BACKSPACE" => 72,
                "ENTER" | "RETURN" => 73,
                "ESC" | "ESCAPE" => 74,
                _ => return None,
            }
        }
    };
    Some((modifiers, key_code))
}

const fn menu_key_display_name(code: u16) -> Option<&'static str> {
    match code {
        1 => Some("A"),
        2 => Some("B"),
        3 => Some("C"),
        4 => Some("D"),
        5 => Some("E"),
        6 => Some("F"),
        7 => Some("G"),
        8 => Some("H"),
        9 => Some("I"),
        10 => Some("J"),
        11 => Some("K"),
        12 => Some("L"),
        13 => Some("M"),
        14 => Some("N"),
        15 => Some("O"),
        16 => Some("P"),
        17 => Some("Q"),
        18 => Some("R"),
        19 => Some("S"),
        20 => Some("T"),
        21 => Some("U"),
        22 => Some("V"),
        23 => Some("W"),
        24 => Some("X"),
        25 => Some("Y"),
        26 => Some("Z"),
        30 => Some("0"),
        31 => Some("1"),
        32 => Some("2"),
        33 => Some("3"),
        34 => Some("4"),
        35 => Some("5"),
        36 => Some("6"),
        37 => Some("7"),
        38 => Some("8"),
        39 => Some("9"),
        41 => Some("F1"),
        42 => Some("F2"),
        43 => Some("F3"),
        44 => Some("F4"),
        45 => Some("F5"),
        46 => Some("F6"),
        47 => Some("F7"),
        48 => Some("F8"),
        49 => Some("F9"),
        50 => Some("F10"),
        51 => Some("F11"),
        52 => Some("F12"),
        60 => Some("Left"),
        61 => Some("Right"),
        62 => Some("Up"),
        63 => Some("Down"),
        64 => Some("Home"),
        65 => Some("End"),
        66 => Some("PgUp"),
        67 => Some("PgDn"),
        68 => Some("Ins"),
        69 => Some("Del"),
        70 => Some("Tab"),
        71 => Some("Space"),
        72 => Some("Backspace"),
        73 => Some("Enter"),
        74 => Some("Esc"),
        80 => Some("-"),
        81 => Some("="),
        82 => Some("["),
        83 => Some("]"),
        84 => Some("\\"),
        85 => Some(";"),
        86 => Some("'"),
        87 => Some(","),
        88 => Some("."),
        89 => Some("/"),
        90 => Some("`"),
        _ => None,
    }
}

/// Human-readable primary modifier prefix (`Cmd` on macOS, `Ctrl` elsewhere).
pub const fn cmd_label() -> &'static str {
    if cfg!(target_os = "macos") {
        "Cmd"
    } else {
        "Ctrl"
    }
}

/// Human-readable alternate modifier prefix (`Option` on macOS, `Alt` elsewhere).
pub const fn alt_label() -> &'static str {
    if cfg!(target_os = "macos") {
        "Option"
    } else {
        "Alt"
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn key_event(key: Key, modifiers: egui::Modifiers) -> egui::Event {
        egui::Event::Key {
            key,
            physical_key: Some(key),
            pressed: true,
            repeat: false,
            modifiers,
        }
    }

    fn run_chords(
        events: Vec<egui::Event>,
        rmb_held: bool,
        hierarchy_focused: bool,
        game_owns_input: bool,
        menus: &[DynamicMenuItem],
    ) -> Vec<ShortcutAction> {
        let mut all = Vec::new();
        for ev in events {
            let ctx = Context::default();
            let raw = egui::RawInput {
                events: vec![ev],
                ..Default::default()
            };
            ctx.begin_pass(raw);
            let mut actions = collect_shortcuts_with_menus(
                &ctx,
                rmb_held,
                hierarchy_focused,
                game_owns_input,
                menus,
            );
            let mut out = ctx.end_pass();
            out.textures_delta.clear();
            all.append(&mut actions);
        }
        all
    }

    #[test]
    fn shortcuts_suppressed_during_rmb_flythrough() {
        let ctx = Context::default();
        let mut raw = egui::RawInput::default();
        raw.events.push(key_event(Key::W, egui::Modifiers::NONE));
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
    fn shortcuts_suppressed_when_text_input_has_focus() {
        let ctx = Context::default();
        let mut text = String::from("hello");
        // Frame 1: create and focus a TextEdit so egui_wants_keyboard_input() becomes true.
        let mut out1 = ctx.run_ui(egui::RawInput::default(), |ui| {
            egui::CentralPanel::default().show(ui, |ui| {
                let resp = ui.text_edit_singleline(&mut text);
                resp.request_focus();
            });
        });
        out1.textures_delta.clear();
        // Frame 2: dispatch single-key + modified editing chords while TextEdit owns keyboard.
        let mut raw = egui::RawInput::default();
        raw.events.push(key_event(Key::W, egui::Modifiers::NONE));
        raw.events.push(key_event(Key::Num2, egui::Modifiers::NONE));
        raw.events.push(key_event(Key::H, egui::Modifiers::NONE));
        raw.events.push(key_event(Key::A, egui::Modifiers::COMMAND));
        raw.events.push(key_event(Key::S, egui::Modifiers::COMMAND));
        raw.events.push(key_event(Key::K, egui::Modifiers::COMMAND));
        let mut captured = Vec::new();
        let mut out2 = ctx.run_ui(raw, |ui| {
            egui::CentralPanel::default().show(ui, |ui| {
                ui.text_edit_singleline(&mut text);
            });
            assert!(ui.ctx().egui_wants_keyboard_input());
            captured = collect_shortcuts(ui.ctx(), false, true, false);
        });
        out2.textures_delta.clear();
        // Only global Cmd/Ctrl+K fires when a text box has keyboard focus.
        assert_eq!(captured, vec![ShortcutAction::OpenQuickSearch]);
    }

    #[test]
    fn shortcuts_map_play_pause_step_and_search() {
        let actions = run_chords(
            vec![
                key_event(Key::K, egui::Modifiers::COMMAND),
                key_event(Key::P, egui::Modifiers::COMMAND),
                key_event(
                    Key::P,
                    egui::Modifiers::COMMAND.plus(egui::Modifiers::SHIFT),
                ),
                key_event(Key::P, egui::Modifiers::COMMAND.plus(egui::Modifiers::ALT)),
            ],
            false,
            false,
            true,
            &[],
        );
        assert_eq!(
            actions,
            vec![
                ShortcutAction::OpenQuickSearch,
                ShortcutAction::TogglePlay,
                ShortcutAction::TogglePause,
                ShortcutAction::StepFrame,
            ]
        );
    }

    #[test]
    fn shortcuts_map_all_scene_view_and_grid_chords() {
        let cmd_shift = egui::Modifiers::COMMAND.plus(egui::Modifiers::SHIFT);
        let cmd_alt = egui::Modifiers::COMMAND.plus(egui::Modifiers::ALT);
        let actions = run_chords(
            vec![
                key_event(Key::Num2, egui::Modifiers::NONE),
                key_event(Key::Backtick, egui::Modifiers::NONE),
                key_event(Key::F, cmd_shift),
                key_event(Key::F, cmd_alt),
                key_event(Key::F, egui::Modifiers::SHIFT),
                key_event(Key::Backslash, egui::Modifiers::NONE),
                key_event(Key::OpenBracket, egui::Modifiers::NONE),
                key_event(Key::CloseBracket, egui::Modifiers::NONE),
                key_event(Key::OpenBracket, egui::Modifiers::SHIFT),
                key_event(Key::CloseBracket, egui::Modifiers::SHIFT),
            ],
            false,
            false,
            false,
            &[],
        );
        assert_eq!(
            actions,
            vec![
                ShortcutAction::Toggle2DMode,
                ShortcutAction::ToggleSceneOverlays,
                ShortcutAction::AlignWithView,
                ShortcutAction::MoveToView,
                ShortcutAction::ToggleLockToSelected,
                ShortcutAction::ToggleGridSnapping,
                ShortcutAction::DecreaseGridSize,
                ShortcutAction::IncreaseGridSize,
                ShortcutAction::PushGridToSelected,
                ShortcutAction::ResetGrid,
            ]
        );
    }

    #[test]
    fn shortcuts_map_selection_visibility_scene_and_window_chords() {
        let cmd = egui::Modifiers::COMMAND;
        let cmd_shift = cmd.plus(egui::Modifiers::SHIFT);
        let alt_shift = egui::Modifiers::ALT.plus(egui::Modifiers::SHIFT);
        let actions = run_chords(
            vec![
                key_event(Key::A, cmd),
                key_event(Key::D, egui::Modifiers::SHIFT),
                key_event(Key::A, alt_shift),
                key_event(Key::N, alt_shift),
                key_event(Key::H, egui::Modifiers::NONE),
                key_event(Key::H, egui::Modifiers::SHIFT),
                key_event(Key::L, egui::Modifiers::NONE),
                key_event(Key::S, cmd),
                key_event(Key::S, cmd_shift),
                key_event(Key::N, cmd),
                key_event(Key::O, cmd),
                key_event(Key::P, egui::Modifiers::NONE),
                key_event(Key::Escape, egui::Modifiers::NONE),
                key_event(Key::R, cmd),
                key_event(Key::Num1, cmd),
                key_event(Key::Num2, cmd),
                key_event(Key::Num3, cmd),
                key_event(Key::Num4, cmd),
                key_event(Key::Num5, cmd),
                key_event(Key::C, cmd_shift),
                key_event(Key::Tab, egui::Modifiers::CTRL),
                key_event(Key::Tab, egui::Modifiers::CTRL.plus(egui::Modifiers::SHIFT)),
            ],
            false,
            true,
            false,
            &[],
        );
        assert_eq!(
            actions,
            vec![
                ShortcutAction::SelectAll,
                ShortcutAction::DeselectAll,
                ShortcutAction::ToggleActiveSelf,
                ShortcutAction::CreateEmptyChild,
                ShortcutAction::ToggleVisibilitySelected,
                ShortcutAction::ToggleIsolateSelected,
                ShortcutAction::TogglePickingSelected,
                ShortcutAction::SaveScene,
                ShortcutAction::SaveSceneAs,
                ShortcutAction::NewScene,
                ShortcutAction::OpenScene,
                ShortcutAction::OpenPrefabInContext,
                ShortcutAction::ExitPrefabStage,
                ShortcutAction::RefreshAssets,
                ShortcutAction::FocusScene,
                ShortcutAction::FocusGame,
                ShortcutAction::FocusInspector,
                ShortcutAction::FocusHierarchy,
                ShortcutAction::FocusProject,
                ShortcutAction::FocusConsole,
                ShortcutAction::NextWindow,
                ShortcutAction::PreviousWindow,
            ]
        );
    }

    #[test]
    fn shortcuts_map_clipboard_and_isolation_chords() {
        let events = vec![
            key_event(Key::C, egui::Modifiers::COMMAND),
            key_event(Key::X, egui::Modifiers::COMMAND),
            key_event(Key::V, egui::Modifiers::COMMAND),
            key_event(Key::D, egui::Modifiers::COMMAND),
            key_event(Key::H, egui::Modifiers::SHIFT),
        ];
        let actions = run_chords(events.clone(), false, true, false, &[]);
        let during_play = run_chords(events, false, true, true, &[]);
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

    #[test]
    fn menu_item_shortcut_token_parser_covers_modifiers_and_named_keys() {
        assert_eq!(
            parse_menu_shortcut_token("%#k"),
            Some((MENU_MOD_COMMAND | MENU_MOD_SHIFT, 11))
        );
        assert_eq!(parse_menu_shortcut_token("&_F5"), Some((MENU_MOD_ALT, 45)));
        assert_eq!(parse_menu_shortcut_token("_g"), Some((0, 7)));
        assert_eq!(
            parse_menu_shortcut_token("%LEFT"),
            Some((MENU_MOD_COMMAND, 60))
        );
        assert_eq!(
            parse_menu_shortcut_token("#SPACE"),
            Some((MENU_MOD_SHIFT, 71))
        );
        assert_eq!(parse_menu_shortcut_token("_PGUP"), Some((0, 66)));
        assert_eq!(parse_menu_shortcut_token("_PGDN"), Some((0, 67)));
        assert_eq!(parse_menu_shortcut_token("_INS"), Some((0, 68)));
        assert_eq!(parse_menu_shortcut_token("_DEL"), Some((0, 69)));
        assert_eq!(parse_menu_shortcut_token("_HOME"), Some((0, 64)));
        assert_eq!(parse_menu_shortcut_token("_END"), Some((0, 65)));
        assert_eq!(parse_menu_shortcut_token("_TAB"), Some((0, 70)));
        assert_eq!(parse_menu_shortcut_token("_F12"), Some((0, 52)));
        assert_eq!(parse_menu_shortcut_token("invalid"), None);
        assert_eq!(parse_menu_shortcut_token("%"), None);
    }

    #[test]
    fn dynamic_menu_item_shortcuts_dispatch_and_respect_suppression() {
        let (mods_a, key_a) = parse_menu_shortcut_token("%#b").unwrap();
        let (mods_b, key_b) = parse_menu_shortcut_token("_g").unwrap();
        let (mods_c, key_c) = parse_menu_shortcut_token("&F6").unwrap();
        let menus = vec![
            DynamicMenuItem {
                path: "Tools/Build Custom".into(),
                display_label: "Build Custom".into(),
                priority: 10,
                enabled: true,
                checked: false,
                is_builtin: false,
                shortcut_modifiers: mods_a,
                shortcut_key: key_a,
                shortcut_display: format_menu_shortcut_chord(mods_a, key_a),
            },
            DynamicMenuItem {
                path: "Tools/Quick Ping".into(),
                display_label: "Quick Ping".into(),
                priority: 20,
                enabled: true,
                checked: false,
                is_builtin: false,
                shortcut_modifiers: mods_b,
                shortcut_key: key_b,
                shortcut_display: format_menu_shortcut_chord(mods_b, key_b),
            },
            DynamicMenuItem {
                path: "Tools/Disabled Action".into(),
                display_label: "Disabled Action".into(),
                priority: 30,
                enabled: false,
                checked: false,
                is_builtin: false,
                shortcut_modifiers: mods_c,
                shortcut_key: key_c,
                shortcut_display: format_menu_shortcut_chord(mods_c, key_c),
            },
        ];

        let fired = run_chords(
            vec![
                key_event(
                    Key::B,
                    egui::Modifiers::COMMAND.plus(egui::Modifiers::SHIFT),
                ),
                key_event(Key::G, egui::Modifiers::NONE),
                key_event(Key::F6, egui::Modifiers::ALT),
            ],
            false,
            false,
            false,
            &menus,
        );
        assert_eq!(
            fired,
            vec![
                ShortcutAction::ExecuteDynamicMenu(0),
                ShortcutAction::ExecuteDynamicMenu(1),
            ]
        );

        // Single-key `_g` must be suppressed during RMB flythrough while `%#b` is suppressed in Play.
        let during_rmb = run_chords(
            vec![key_event(Key::G, egui::Modifiers::NONE)],
            true,
            false,
            false,
            &menus,
        );
        assert!(during_rmb.is_empty());

        let during_play = run_chords(
            vec![
                key_event(
                    Key::B,
                    egui::Modifiers::COMMAND.plus(egui::Modifiers::SHIFT),
                ),
                key_event(Key::G, egui::Modifiers::NONE),
            ],
            false,
            false,
            true,
            &menus,
        );
        assert!(during_play.is_empty());

        // Modified Delete / F2 chords must dispatch to dynamic `[MenuItem]` rather than
        // colliding with unmodified DeleteSelected / RenameSelected.
        let (mods_del, key_del) = parse_menu_shortcut_token("%DEL").unwrap();
        let (mods_f2, key_f2) = parse_menu_shortcut_token("&F2").unwrap();
        let chord_menus = vec![
            DynamicMenuItem {
                path: "Tools/Force Delete".into(),
                display_label: "Force Delete".into(),
                priority: 10,
                enabled: true,
                checked: false,
                is_builtin: false,
                shortcut_modifiers: mods_del,
                shortcut_key: key_del,
                shortcut_display: format_menu_shortcut_chord(mods_del, key_del),
            },
            DynamicMenuItem {
                path: "Tools/Batch Rename".into(),
                display_label: "Batch Rename".into(),
                priority: 20,
                enabled: true,
                checked: false,
                is_builtin: false,
                shortcut_modifiers: mods_f2,
                shortcut_key: key_f2,
                shortcut_display: format_menu_shortcut_chord(mods_f2, key_f2),
            },
        ];
        let modified_chords = run_chords(
            vec![
                key_event(Key::Delete, egui::Modifiers::COMMAND),
                key_event(Key::F2, egui::Modifiers::ALT),
                key_event(Key::Delete, egui::Modifiers::NONE),
                key_event(Key::F2, egui::Modifiers::NONE),
            ],
            false,
            false,
            false,
            &chord_menus,
        );
        assert_eq!(
            modified_chords,
            vec![
                ShortcutAction::ExecuteDynamicMenu(0),
                ShortcutAction::ExecuteDynamicMenu(1),
                ShortcutAction::DeleteSelected,
                ShortcutAction::RenameSelected,
            ]
        );
    }
}
