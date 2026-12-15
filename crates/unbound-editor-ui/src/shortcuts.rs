//! Central Unity 6000.0 keyboard shortcut manager (macOS `Cmd` vs Linux/Windows `Ctrl`),
//! customizable shortcut profiles with conflict detection, zero-allocation compiled lookup table,
//! and dynamic `[MenuItem]` shortcut chord decoding and dispatch.
//!
//! Never fires single-key scene/tool shortcuts while the user is typing in any text field,
//! holding RMB for Scene camera flythrough, capturing a shortcut rebind, or when Play Mode
//! Game View captures keyboard input.

use crate::state::{DynamicMenuItem, EditorTool};
use egui::{Context, Key};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::path::{Path, PathBuf};
use std::sync::OnceLock;
use unbound_runtime::editor_gui_ffi::{
    MENU_MOD_ALT, MENU_MOD_COMMAND, MENU_MOD_CTRL, MENU_MOD_SHIFT,
};

pub const DEFAULT_PROFILE_NAME: &str = "Default";

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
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
    OpenPreferences,
    OpenShortcutsManager,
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

/// Top-level shortcut categories shown in the Shortcuts Manager category tree.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum ShortcutCategory {
    File,
    Edit,
    Tools,
    SceneView,
    PlayMode,
    Window,
    MenuItem,
}

impl ShortcutCategory {
    pub const ALL: [Self; 7] = [
        Self::File,
        Self::Edit,
        Self::Tools,
        Self::SceneView,
        Self::PlayMode,
        Self::Window,
        Self::MenuItem,
    ];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::File => "File",
            Self::Edit => "Edit",
            Self::Tools => "Tools",
            Self::SceneView => "Scene View",
            Self::PlayMode => "Play Mode",
            Self::Window => "Window",
            Self::MenuItem => "MenuItem",
        }
    }
}

/// Scope of a shortcut binding (drives blue Global vs green Contextual highlighting on the
/// visual keyboard map and conflict overlap checks).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum ShortcutScope {
    Global,
    Contextual,
}

impl ShortcutScope {
    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Global => "Global",
            Self::Contextual => "Contextual",
        }
    }
}

/// Visual highlight status of a key on the interactive keyboard map for the active modifier pills.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum KeyVisualStatus {
    Unbound,
    Global,
    Contextual,
    Conflict,
}

/// Serializable ANSI keyboard key enum mapped 1-to-1 to `egui::Key`.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum ShortcutKey {
    Escape,
    F1,
    F2,
    F3,
    F4,
    F5,
    F6,
    F7,
    F8,
    F9,
    F10,
    F11,
    F12,
    Backtick,
    Num1,
    Num2,
    Num3,
    Num4,
    Num5,
    Num6,
    Num7,
    Num8,
    Num9,
    Num0,
    Minus,
    Equals,
    Backspace,
    Tab,
    Q,
    W,
    E,
    R,
    T,
    Y,
    U,
    I,
    O,
    P,
    OpenBracket,
    CloseBracket,
    Backslash,
    A,
    S,
    D,
    F,
    G,
    H,
    J,
    K,
    L,
    Semicolon,
    Quote,
    Enter,
    Z,
    X,
    C,
    V,
    B,
    N,
    M,
    Comma,
    Period,
    Slash,
    Space,
    Insert,
    Delete,
    Home,
    End,
    PageUp,
    PageDown,
    ArrowUp,
    ArrowDown,
    ArrowLeft,
    ArrowRight,
}

impl ShortcutKey {
    pub const fn to_egui_key(self) -> Key {
        match self {
            Self::Escape => Key::Escape,
            Self::F1 => Key::F1,
            Self::F2 => Key::F2,
            Self::F3 => Key::F3,
            Self::F4 => Key::F4,
            Self::F5 => Key::F5,
            Self::F6 => Key::F6,
            Self::F7 => Key::F7,
            Self::F8 => Key::F8,
            Self::F9 => Key::F9,
            Self::F10 => Key::F10,
            Self::F11 => Key::F11,
            Self::F12 => Key::F12,
            Self::Backtick => Key::Backtick,
            Self::Num1 => Key::Num1,
            Self::Num2 => Key::Num2,
            Self::Num3 => Key::Num3,
            Self::Num4 => Key::Num4,
            Self::Num5 => Key::Num5,
            Self::Num6 => Key::Num6,
            Self::Num7 => Key::Num7,
            Self::Num8 => Key::Num8,
            Self::Num9 => Key::Num9,
            Self::Num0 => Key::Num0,
            Self::Minus => Key::Minus,
            Self::Equals => Key::Equals,
            Self::Backspace => Key::Backspace,
            Self::Tab => Key::Tab,
            Self::Q => Key::Q,
            Self::W => Key::W,
            Self::E => Key::E,
            Self::R => Key::R,
            Self::T => Key::T,
            Self::Y => Key::Y,
            Self::U => Key::U,
            Self::I => Key::I,
            Self::O => Key::O,
            Self::P => Key::P,
            Self::OpenBracket => Key::OpenBracket,
            Self::CloseBracket => Key::CloseBracket,
            Self::Backslash => Key::Backslash,
            Self::A => Key::A,
            Self::S => Key::S,
            Self::D => Key::D,
            Self::F => Key::F,
            Self::G => Key::G,
            Self::H => Key::H,
            Self::J => Key::J,
            Self::K => Key::K,
            Self::L => Key::L,
            Self::Semicolon => Key::Semicolon,
            Self::Quote => Key::Quote,
            Self::Enter => Key::Enter,
            Self::Z => Key::Z,
            Self::X => Key::X,
            Self::C => Key::C,
            Self::V => Key::V,
            Self::B => Key::B,
            Self::N => Key::N,
            Self::M => Key::M,
            Self::Comma => Key::Comma,
            Self::Period => Key::Period,
            Self::Slash => Key::Slash,
            Self::Space => Key::Space,
            Self::Insert => Key::Insert,
            Self::Delete => Key::Delete,
            Self::Home => Key::Home,
            Self::End => Key::End,
            Self::PageUp => Key::PageUp,
            Self::PageDown => Key::PageDown,
            Self::ArrowUp => Key::ArrowUp,
            Self::ArrowDown => Key::ArrowDown,
            Self::ArrowLeft => Key::ArrowLeft,
            Self::ArrowRight => Key::ArrowRight,
        }
    }

    pub const fn from_egui_key(key: Key) -> Option<Self> {
        match key {
            Key::Escape => Some(Self::Escape),
            Key::F1 => Some(Self::F1),
            Key::F2 => Some(Self::F2),
            Key::F3 => Some(Self::F3),
            Key::F4 => Some(Self::F4),
            Key::F5 => Some(Self::F5),
            Key::F6 => Some(Self::F6),
            Key::F7 => Some(Self::F7),
            Key::F8 => Some(Self::F8),
            Key::F9 => Some(Self::F9),
            Key::F10 => Some(Self::F10),
            Key::F11 => Some(Self::F11),
            Key::F12 => Some(Self::F12),
            Key::Backtick => Some(Self::Backtick),
            Key::Num1 => Some(Self::Num1),
            Key::Num2 => Some(Self::Num2),
            Key::Num3 => Some(Self::Num3),
            Key::Num4 => Some(Self::Num4),
            Key::Num5 => Some(Self::Num5),
            Key::Num6 => Some(Self::Num6),
            Key::Num7 => Some(Self::Num7),
            Key::Num8 => Some(Self::Num8),
            Key::Num9 => Some(Self::Num9),
            Key::Num0 => Some(Self::Num0),
            Key::Minus => Some(Self::Minus),
            Key::Equals => Some(Self::Equals),
            Key::Backspace => Some(Self::Backspace),
            Key::Tab => Some(Self::Tab),
            Key::Q => Some(Self::Q),
            Key::W => Some(Self::W),
            Key::E => Some(Self::E),
            Key::R => Some(Self::R),
            Key::T => Some(Self::T),
            Key::Y => Some(Self::Y),
            Key::U => Some(Self::U),
            Key::I => Some(Self::I),
            Key::O => Some(Self::O),
            Key::P => Some(Self::P),
            Key::OpenBracket | Key::OpenCurlyBracket => Some(Self::OpenBracket),
            Key::CloseBracket | Key::CloseCurlyBracket => Some(Self::CloseBracket),
            Key::Backslash => Some(Self::Backslash),
            Key::A => Some(Self::A),
            Key::S => Some(Self::S),
            Key::D => Some(Self::D),
            Key::F => Some(Self::F),
            Key::G => Some(Self::G),
            Key::H => Some(Self::H),
            Key::J => Some(Self::J),
            Key::K => Some(Self::K),
            Key::L => Some(Self::L),
            Key::Semicolon => Some(Self::Semicolon),
            Key::Quote => Some(Self::Quote),
            Key::Enter => Some(Self::Enter),
            Key::Z => Some(Self::Z),
            Key::X => Some(Self::X),
            Key::C => Some(Self::C),
            Key::V => Some(Self::V),
            Key::B => Some(Self::B),
            Key::N => Some(Self::N),
            Key::M => Some(Self::M),
            Key::Comma => Some(Self::Comma),
            Key::Period => Some(Self::Period),
            Key::Slash => Some(Self::Slash),
            Key::Space => Some(Self::Space),
            Key::Insert => Some(Self::Insert),
            Key::Delete => Some(Self::Delete),
            Key::Home => Some(Self::Home),
            Key::End => Some(Self::End),
            Key::PageUp => Some(Self::PageUp),
            Key::PageDown => Some(Self::PageDown),
            Key::ArrowUp => Some(Self::ArrowUp),
            Key::ArrowDown => Some(Self::ArrowDown),
            Key::ArrowLeft => Some(Self::ArrowLeft),
            Key::ArrowRight => Some(Self::ArrowRight),
            _ => None,
        }
    }

    pub const fn from_menu_key_code(code: u16) -> Option<Self> {
        let Some(k) = menu_key_to_egui(code) else {
            return None;
        };
        Self::from_egui_key(k)
    }

    /// Short keycap label for painting the visual ANSI keyboard map.
    pub const fn keycap_label(self) -> &'static str {
        match self {
            Self::Escape => "Esc",
            Self::F1 => "F1",
            Self::F2 => "F2",
            Self::F3 => "F3",
            Self::F4 => "F4",
            Self::F5 => "F5",
            Self::F6 => "F6",
            Self::F7 => "F7",
            Self::F8 => "F8",
            Self::F9 => "F9",
            Self::F10 => "F10",
            Self::F11 => "F11",
            Self::F12 => "F12",
            Self::Backtick => "`",
            Self::Num1 => "1",
            Self::Num2 => "2",
            Self::Num3 => "3",
            Self::Num4 => "4",
            Self::Num5 => "5",
            Self::Num6 => "6",
            Self::Num7 => "7",
            Self::Num8 => "8",
            Self::Num9 => "9",
            Self::Num0 => "0",
            Self::Minus => "-",
            Self::Equals => "=",
            Self::Backspace => "Bksp",
            Self::Tab => "Tab",
            Self::Q => "Q",
            Self::W => "W",
            Self::E => "E",
            Self::R => "R",
            Self::T => "T",
            Self::Y => "Y",
            Self::U => "U",
            Self::I => "I",
            Self::O => "O",
            Self::P => "P",
            Self::OpenBracket => "[",
            Self::CloseBracket => "]",
            Self::Backslash => "\\",
            Self::A => "A",
            Self::S => "S",
            Self::D => "D",
            Self::F => "F",
            Self::G => "G",
            Self::H => "H",
            Self::J => "J",
            Self::K => "K",
            Self::L => "L",
            Self::Semicolon => ";",
            Self::Quote => "'",
            Self::Enter => "Enter",
            Self::Z => "Z",
            Self::X => "X",
            Self::C => "C",
            Self::V => "V",
            Self::B => "B",
            Self::N => "N",
            Self::M => "M",
            Self::Comma => ",",
            Self::Period => ".",
            Self::Slash => "/",
            Self::Space => "Space",
            Self::Insert => "Ins",
            Self::Delete => "Del",
            Self::Home => "Home",
            Self::End => "End",
            Self::PageUp => "PgUp",
            Self::PageDown => "PgDn",
            Self::ArrowUp => "Up",
            Self::ArrowDown => "Dn",
            Self::ArrowLeft => "Lt",
            Self::ArrowRight => "Rt",
        }
    }

    /// Readable key name for menu shortcut hints and the Shortcuts Manager table.
    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Backspace => "Backspace",
            Self::ArrowUp => "Up",
            Self::ArrowDown => "Down",
            Self::ArrowLeft => "Left",
            Self::ArrowRight => "Right",
            other => other.keycap_label(),
        }
    }
}

/// Serializable keyboard chord (key + modifier flags).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub struct ShortcutChord {
    pub key: ShortcutKey,
    #[serde(default)]
    pub cmd: bool,
    #[serde(default)]
    pub shift: bool,
    #[serde(default)]
    pub alt: bool,
    #[serde(default)]
    pub ctrl: bool,
}

impl ShortcutChord {
    pub const fn new(key: ShortcutKey, cmd: bool, shift: bool, alt: bool, ctrl: bool) -> Self {
        Self {
            key,
            cmd,
            shift,
            alt,
            ctrl,
        }
    }

    pub const fn key(key: ShortcutKey) -> Self {
        Self::new(key, false, false, false, false)
    }

    pub const fn cmd(key: ShortcutKey) -> Self {
        Self::new(key, true, false, false, false)
    }

    pub const fn cmd_shift(key: ShortcutKey) -> Self {
        Self::new(key, true, true, false, false)
    }

    pub const fn cmd_alt(key: ShortcutKey) -> Self {
        Self::new(key, true, false, true, false)
    }

    pub const fn shift(key: ShortcutKey) -> Self {
        Self::new(key, false, true, false, false)
    }

    pub const fn alt_shift(key: ShortcutKey) -> Self {
        Self::new(key, false, true, true, false)
    }

    pub const fn ctrl_physical(key: ShortcutKey) -> Self {
        Self::new(key, false, false, false, true)
    }

    pub const fn ctrl_physical_shift(key: ShortcutKey) -> Self {
        Self::new(key, false, true, false, true)
    }

    /// Normalizes platform modifier representation so Linux/Windows fold `ctrl` into `cmd`.
    pub const fn normalized(self) -> Self {
        if cfg!(target_os = "macos") {
            self
        } else {
            Self {
                key: self.key,
                cmd: self.cmd || self.ctrl,
                shift: self.shift,
                alt: self.alt,
                ctrl: false,
            }
        }
    }

    pub const fn has_non_shift_modifier(self) -> bool {
        self.cmd || self.alt || self.ctrl
    }

    pub fn from_menu_shortcut(modifiers: u8, key_code: u16) -> Option<Self> {
        let key = ShortcutKey::from_menu_key_code(key_code)?;
        Some(
            Self {
                key,
                cmd: (modifiers & MENU_MOD_COMMAND) != 0,
                shift: (modifiers & MENU_MOD_SHIFT) != 0,
                alt: (modifiers & MENU_MOD_ALT) != 0,
                ctrl: (modifiers & MENU_MOD_CTRL) != 0,
            }
            .normalized(),
        )
    }

    pub fn from_egui_event(key: Key, modifiers: egui::Modifiers) -> Option<Self> {
        let shift_folded = matches!(key, Key::OpenCurlyBracket | Key::CloseCurlyBracket);
        let sk = ShortcutKey::from_egui_key(key)?;
        let shift = modifiers.shift || shift_folded;
        if cfg!(target_os = "macos") {
            Some(Self {
                key: sk,
                cmd: modifiers.command,
                shift,
                alt: modifiers.alt,
                ctrl: modifiers.ctrl,
            })
        } else {
            Some(Self {
                key: sk,
                cmd: modifiers.command || modifiers.ctrl,
                shift,
                alt: modifiers.alt,
                ctrl: false,
            })
        }
    }

    /// Returns whether this chord matches an incoming `egui` key press event.
    pub fn matches_event(self, key: Key, modifiers: egui::Modifiers) -> bool {
        let target_key = self.key.to_egui_key();
        let folded_shift_match = self.shift
            && ((self.key == ShortcutKey::OpenBracket && key == Key::OpenCurlyBracket)
                || (self.key == ShortcutKey::CloseBracket && key == Key::CloseCurlyBracket));
        if key != target_key && !folded_shift_match {
            return false;
        }
        if !folded_shift_match && modifiers.shift != self.shift {
            return false;
        }
        if modifiers.alt != self.alt {
            return false;
        }
        if cfg!(target_os = "macos") {
            let want_cmd = self.cmd;
            let want_ctrl = self.ctrl;
            modifiers.command == want_cmd && modifiers.ctrl == want_ctrl
        } else {
            let want_primary = self.cmd || self.ctrl;
            (modifiers.command || modifiers.ctrl) == want_primary
        }
    }

    /// Formats a human-readable chord string (`Ctrl+Shift+S` on Linux/Windows, `Cmd+Shift+S` on macOS).
    pub fn format_display(self) -> String {
        let mut out = String::with_capacity(24);
        if cfg!(target_os = "macos") {
            if self.ctrl {
                out.push_str("Ctrl+");
            }
            if self.alt {
                out.push_str("Option+");
            }
            if self.shift {
                out.push_str("Shift+");
            }
            if self.cmd {
                out.push_str("Cmd+");
            }
        } else {
            if self.cmd || self.ctrl {
                out.push_str("Ctrl+");
            }
            if self.alt {
                out.push_str("Alt+");
            }
            if self.shift {
                out.push_str("Shift+");
            }
        }
        out.push_str(self.key.display_name());
        out
    }

    /// Key-map modifier filter matching helper (compares against active modifier toggle pills).
    pub const fn matches_modifier_filter(
        self,
        cmd: bool,
        shift: bool,
        alt: bool,
        ctrl: bool,
    ) -> bool {
        let n = self.normalized();
        if cfg!(target_os = "macos") {
            n.cmd == cmd && n.shift == shift && n.alt == alt && n.ctrl == ctrl
        } else {
            n.cmd == (cmd || ctrl) && n.shift == shift && n.alt == alt
        }
    }
}

/// Static descriptor for every built-in Unity 6000.0 editor shortcut command.
#[derive(Clone, Copy, Debug)]
pub struct ShortcutDescriptor {
    pub id: &'static str,
    pub display_name: &'static str,
    pub category: ShortcutCategory,
    pub scope: ShortcutScope,
    pub action: ShortcutAction,
    pub default_chord: Option<ShortcutChord>,
    pub alt_default_chord: Option<ShortcutChord>,
    pub allow_in_play_mode: bool,
    pub suppress_on_rmb: bool,
    pub alt_macos_only: bool,
    pub alt_requires_hierarchy_focus: bool,
}

const fn desc(
    id: &'static str,
    display_name: &'static str,
    category: ShortcutCategory,
    scope: ShortcutScope,
    action: ShortcutAction,
    default_chord: Option<ShortcutChord>,
) -> ShortcutDescriptor {
    ShortcutDescriptor {
        id,
        display_name,
        category,
        scope,
        action,
        default_chord,
        alt_default_chord: None,
        allow_in_play_mode: false,
        suppress_on_rmb: false,
        alt_macos_only: false,
        alt_requires_hierarchy_focus: false,
    }
}

const fn desc_play_global(
    id: &'static str,
    display_name: &'static str,
    category: ShortcutCategory,
    action: ShortcutAction,
    default_chord: Option<ShortcutChord>,
) -> ShortcutDescriptor {
    ShortcutDescriptor {
        allow_in_play_mode: true,
        ..desc(
            id,
            display_name,
            category,
            ShortcutScope::Global,
            action,
            default_chord,
        )
    }
}

const fn desc_scene_ctx(
    id: &'static str,
    display_name: &'static str,
    category: ShortcutCategory,
    action: ShortcutAction,
    default_chord: ShortcutChord,
) -> ShortcutDescriptor {
    ShortcutDescriptor {
        suppress_on_rmb: true,
        ..desc(
            id,
            display_name,
            category,
            ShortcutScope::Contextual,
            action,
            Some(default_chord),
        )
    }
}

const PREFERENCES_DEFAULT_CHORD: Option<ShortcutChord> = if cfg!(target_os = "macos") {
    Some(ShortcutChord::cmd(ShortcutKey::Comma))
} else {
    None
};

const DELETE_DEFAULT_CHORD: ShortcutChord = if cfg!(target_os = "macos") {
    ShortcutChord::cmd(ShortcutKey::Backspace)
} else {
    ShortcutChord::key(ShortcutKey::Delete)
};

const DELETE_ALT_CHORD: Option<ShortcutChord> = if cfg!(target_os = "macos") {
    Some(ShortcutChord::key(ShortcutKey::Delete))
} else {
    None
};

/// Canonical table of all built-in Unbound / Unity 6000.0 editor shortcuts.
pub const BUILTIN_SHORTCUTS: &[ShortcutDescriptor] = &[
    // Play Mode & Always-Available Global Chords
    desc_play_global(
        "Main Menu/Edit/Quick Search",
        "Quick Search",
        ShortcutCategory::Edit,
        ShortcutAction::OpenQuickSearch,
        Some(ShortcutChord::cmd(ShortcutKey::K)),
    ),
    desc_play_global(
        "Main Menu/Edit/Step",
        "Step Frame",
        ShortcutCategory::PlayMode,
        ShortcutAction::StepFrame,
        Some(ShortcutChord::cmd_alt(ShortcutKey::P)),
    ),
    desc_play_global(
        "Main Menu/Edit/Pause",
        "Pause / Resume",
        ShortcutCategory::PlayMode,
        ShortcutAction::TogglePause,
        Some(ShortcutChord::cmd_shift(ShortcutKey::P)),
    ),
    desc_play_global(
        "Main Menu/Edit/Play",
        "Play / Stop",
        ShortcutCategory::PlayMode,
        ShortcutAction::TogglePlay,
        Some(ShortcutChord::cmd(ShortcutKey::P)),
    ),
    desc_play_global(
        "Main Menu/Edit/Preferences",
        "Preferences...",
        ShortcutCategory::Edit,
        ShortcutAction::OpenPreferences,
        PREFERENCES_DEFAULT_CHORD,
    ),
    desc_play_global(
        "Main Menu/Edit/Shortcuts",
        "Shortcuts...",
        ShortcutCategory::Edit,
        ShortcutAction::OpenShortcutsManager,
        None,
    ),
    // File & Scene
    desc(
        "Main Menu/File/Save As",
        "Save As...",
        ShortcutCategory::File,
        ShortcutScope::Global,
        ShortcutAction::SaveSceneAs,
        Some(ShortcutChord::cmd_shift(ShortcutKey::S)),
    ),
    desc(
        "Main Menu/File/Save",
        "Save Scene",
        ShortcutCategory::File,
        ShortcutScope::Global,
        ShortcutAction::SaveScene,
        Some(ShortcutChord::cmd(ShortcutKey::S)),
    ),
    desc(
        "Main Menu/File/New Scene",
        "New Scene",
        ShortcutCategory::File,
        ShortcutScope::Global,
        ShortcutAction::NewScene,
        Some(ShortcutChord::cmd(ShortcutKey::N)),
    ),
    desc(
        "Main Menu/File/Open Scene",
        "Open Scene...",
        ShortcutCategory::File,
        ShortcutScope::Global,
        ShortcutAction::OpenScene,
        Some(ShortcutChord::cmd(ShortcutKey::O)),
    ),
    desc(
        "Main Menu/Assets/Refresh",
        "Refresh Assets",
        ShortcutCategory::File,
        ShortcutScope::Global,
        ShortcutAction::RefreshAssets,
        Some(ShortcutChord::cmd(ShortcutKey::R)),
    ),
    // Edit & Selection
    ShortcutDescriptor {
        alt_default_chord: Some(ShortcutChord::cmd(ShortcutKey::Y)),
        ..desc(
            "Main Menu/Edit/Redo",
            "Redo",
            ShortcutCategory::Edit,
            ShortcutScope::Global,
            ShortcutAction::Redo,
            Some(ShortcutChord::cmd_shift(ShortcutKey::Z)),
        )
    },
    desc(
        "Main Menu/Edit/Undo",
        "Undo",
        ShortcutCategory::Edit,
        ShortcutScope::Global,
        ShortcutAction::Undo,
        Some(ShortcutChord::cmd(ShortcutKey::Z)),
    ),
    desc(
        "Main Menu/GameObject/Create Empty",
        "Create Empty",
        ShortcutCategory::Edit,
        ShortcutScope::Global,
        ShortcutAction::CreateEmpty,
        Some(ShortcutChord::cmd_shift(ShortcutKey::N)),
    ),
    desc(
        "Main Menu/GameObject/Create Empty Child",
        "Create Empty Child",
        ShortcutCategory::Edit,
        ShortcutScope::Global,
        ShortcutAction::CreateEmptyChild,
        Some(ShortcutChord::alt_shift(ShortcutKey::N)),
    ),
    desc(
        "Main Menu/GameObject/Toggle Active State",
        "Toggle Active State",
        ShortcutCategory::Edit,
        ShortcutScope::Global,
        ShortcutAction::ToggleActiveSelf,
        Some(ShortcutChord::alt_shift(ShortcutKey::A)),
    ),
    desc(
        "Main Menu/Edit/Select All",
        "Select All",
        ShortcutCategory::Edit,
        ShortcutScope::Global,
        ShortcutAction::SelectAll,
        Some(ShortcutChord::cmd(ShortcutKey::A)),
    ),
    desc(
        "Main Menu/Edit/Copy",
        "Copy",
        ShortcutCategory::Edit,
        ShortcutScope::Global,
        ShortcutAction::CopySelected,
        Some(ShortcutChord::cmd(ShortcutKey::C)),
    ),
    desc(
        "Main Menu/Edit/Cut",
        "Cut",
        ShortcutCategory::Edit,
        ShortcutScope::Global,
        ShortcutAction::CutSelected,
        Some(ShortcutChord::cmd(ShortcutKey::X)),
    ),
    desc(
        "Main Menu/Edit/Paste",
        "Paste",
        ShortcutCategory::Edit,
        ShortcutScope::Global,
        ShortcutAction::PasteSelected,
        Some(ShortcutChord::cmd(ShortcutKey::V)),
    ),
    desc(
        "Main Menu/Edit/Duplicate",
        "Duplicate",
        ShortcutCategory::Edit,
        ShortcutScope::Global,
        ShortcutAction::DuplicateSelected,
        Some(ShortcutChord::cmd(ShortcutKey::D)),
    ),
    ShortcutDescriptor {
        alt_default_chord: DELETE_ALT_CHORD,
        ..desc(
            "Main Menu/Edit/Delete",
            "Delete",
            ShortcutCategory::Edit,
            ShortcutScope::Global,
            ShortcutAction::DeleteSelected,
            Some(DELETE_DEFAULT_CHORD),
        )
    },
    ShortcutDescriptor {
        alt_default_chord: Some(ShortcutChord::key(ShortcutKey::Enter)),
        alt_macos_only: true,
        alt_requires_hierarchy_focus: true,
        ..desc(
            "Main Menu/Edit/Rename",
            "Rename",
            ShortcutCategory::Edit,
            ShortcutScope::Contextual,
            ShortcutAction::RenameSelected,
            Some(ShortcutChord::key(ShortcutKey::F2)),
        )
    },
    desc(
        "Stage/Exit Prefab Stage",
        "Exit Prefab Stage",
        ShortcutCategory::Edit,
        ShortcutScope::Contextual,
        ShortcutAction::ExitPrefabStage,
        Some(ShortcutChord::key(ShortcutKey::Escape)),
    ),
    desc_scene_ctx(
        "Main Menu/Edit/Deselect All",
        "Deselect All",
        ShortcutCategory::Edit,
        ShortcutAction::DeselectAll,
        ShortcutChord::shift(ShortcutKey::D),
    ),
    // Window & Panels
    desc(
        "Main Menu/Window/Maximize",
        "Maximize Hovered Tab",
        ShortcutCategory::Window,
        ShortcutScope::Global,
        ShortcutAction::MaximizeHoveredTab,
        Some(ShortcutChord::shift(ShortcutKey::Space)),
    ),
    desc(
        "Main Menu/Window/General/Scene",
        "Focus Scene",
        ShortcutCategory::Window,
        ShortcutScope::Global,
        ShortcutAction::FocusScene,
        Some(ShortcutChord::cmd(ShortcutKey::Num1)),
    ),
    desc(
        "Main Menu/Window/General/Game",
        "Focus Game",
        ShortcutCategory::Window,
        ShortcutScope::Global,
        ShortcutAction::FocusGame,
        Some(ShortcutChord::cmd(ShortcutKey::Num2)),
    ),
    desc(
        "Main Menu/Window/General/Inspector",
        "Focus Inspector",
        ShortcutCategory::Window,
        ShortcutScope::Global,
        ShortcutAction::FocusInspector,
        Some(ShortcutChord::cmd(ShortcutKey::Num3)),
    ),
    desc(
        "Main Menu/Window/General/Hierarchy",
        "Focus Hierarchy",
        ShortcutCategory::Window,
        ShortcutScope::Global,
        ShortcutAction::FocusHierarchy,
        Some(ShortcutChord::cmd(ShortcutKey::Num4)),
    ),
    desc(
        "Main Menu/Window/General/Project",
        "Focus Project",
        ShortcutCategory::Window,
        ShortcutScope::Global,
        ShortcutAction::FocusProject,
        Some(ShortcutChord::cmd(ShortcutKey::Num5)),
    ),
    desc(
        "Main Menu/Window/General/Console",
        "Focus Console",
        ShortcutCategory::Window,
        ShortcutScope::Global,
        ShortcutAction::FocusConsole,
        Some(ShortcutChord::cmd_shift(ShortcutKey::C)),
    ),
    desc(
        "Main Menu/Window/Next Window",
        "Next Window",
        ShortcutCategory::Window,
        ShortcutScope::Global,
        ShortcutAction::NextWindow,
        Some(ShortcutChord::ctrl_physical(ShortcutKey::Tab)),
    ),
    desc(
        "Main Menu/Window/Previous Window",
        "Previous Window",
        ShortcutCategory::Window,
        ShortcutScope::Global,
        ShortcutAction::PreviousWindow,
        Some(ShortcutChord::ctrl_physical_shift(ShortcutKey::Tab)),
    ),
    // Tools
    desc_scene_ctx(
        "Tools/View",
        "View Tool",
        ShortcutCategory::Tools,
        ShortcutAction::SetTool(EditorTool::View),
        ShortcutChord::key(ShortcutKey::Q),
    ),
    desc_scene_ctx(
        "Tools/Move",
        "Move Tool",
        ShortcutCategory::Tools,
        ShortcutAction::SetTool(EditorTool::Move),
        ShortcutChord::key(ShortcutKey::W),
    ),
    desc_scene_ctx(
        "Tools/Rotate",
        "Rotate Tool",
        ShortcutCategory::Tools,
        ShortcutAction::SetTool(EditorTool::Rotate),
        ShortcutChord::key(ShortcutKey::E),
    ),
    desc_scene_ctx(
        "Tools/Scale",
        "Scale Tool",
        ShortcutCategory::Tools,
        ShortcutAction::SetTool(EditorTool::Scale),
        ShortcutChord::key(ShortcutKey::R),
    ),
    desc_scene_ctx(
        "Tools/Rect",
        "Rect Tool",
        ShortcutCategory::Tools,
        ShortcutAction::SetTool(EditorTool::Rect),
        ShortcutChord::key(ShortcutKey::T),
    ),
    desc_scene_ctx(
        "Tools/Transform",
        "Transform Tool",
        ShortcutCategory::Tools,
        ShortcutAction::SetTool(EditorTool::Transform),
        ShortcutChord::key(ShortcutKey::Y),
    ),
    desc_scene_ctx(
        "Tools/Pivot Mode",
        "Toggle Pivot / Center",
        ShortcutCategory::Tools,
        ShortcutAction::TogglePivotMode,
        ShortcutChord::key(ShortcutKey::Z),
    ),
    desc_scene_ctx(
        "Tools/Pivot Rotation",
        "Toggle Local / Global",
        ShortcutCategory::Tools,
        ShortcutAction::TogglePivotSpace,
        ShortcutChord::key(ShortcutKey::X),
    ),
    // Scene View & Grid & Visibility
    desc(
        "Main Menu/GameObject/Align With View",
        "Align With View",
        ShortcutCategory::SceneView,
        ShortcutScope::Global,
        ShortcutAction::AlignWithView,
        Some(ShortcutChord::cmd_shift(ShortcutKey::F)),
    ),
    desc(
        "Main Menu/GameObject/Move To View",
        "Move To View",
        ShortcutCategory::SceneView,
        ShortcutScope::Global,
        ShortcutAction::MoveToView,
        Some(ShortcutChord::cmd_alt(ShortcutKey::F)),
    ),
    desc_scene_ctx(
        "Scene View/2D Mode",
        "Toggle 2D Mode",
        ShortcutCategory::SceneView,
        ShortcutAction::Toggle2DMode,
        ShortcutChord::key(ShortcutKey::Num2),
    ),
    desc_scene_ctx(
        "Scene View/Frame Selected",
        "Frame Selected",
        ShortcutCategory::SceneView,
        ShortcutAction::FrameSelected,
        ShortcutChord::key(ShortcutKey::F),
    ),
    desc_scene_ctx(
        "Scene View/Lock View to Selected",
        "Lock View to Selected",
        ShortcutCategory::SceneView,
        ShortcutAction::ToggleLockToSelected,
        ShortcutChord::shift(ShortcutKey::F),
    ),
    desc_scene_ctx(
        "Scene View/Open Prefab in Context",
        "Open Prefab in Context",
        ShortcutCategory::SceneView,
        ShortcutAction::OpenPrefabInContext,
        ShortcutChord::key(ShortcutKey::P),
    ),
    desc_scene_ctx(
        "Scene View/Toggle Overlays",
        "Toggle Scene Overlays",
        ShortcutCategory::SceneView,
        ShortcutAction::ToggleSceneOverlays,
        ShortcutChord::key(ShortcutKey::Backtick),
    ),
    desc_scene_ctx(
        "Grid/Toggle Grid Snapping",
        "Toggle Grid Snapping",
        ShortcutCategory::SceneView,
        ShortcutAction::ToggleGridSnapping,
        ShortcutChord::key(ShortcutKey::Backslash),
    ),
    desc_scene_ctx(
        "Grid/Decrease Grid Size",
        "Decrease Grid Size",
        ShortcutCategory::SceneView,
        ShortcutAction::DecreaseGridSize,
        ShortcutChord::key(ShortcutKey::OpenBracket),
    ),
    desc_scene_ctx(
        "Grid/Increase Grid Size",
        "Increase Grid Size",
        ShortcutCategory::SceneView,
        ShortcutAction::IncreaseGridSize,
        ShortcutChord::key(ShortcutKey::CloseBracket),
    ),
    desc_scene_ctx(
        "Grid/Push Grid to Selected",
        "Push Grid to Selected",
        ShortcutCategory::SceneView,
        ShortcutAction::PushGridToSelected,
        ShortcutChord::shift(ShortcutKey::OpenBracket),
    ),
    desc_scene_ctx(
        "Grid/Reset Grid",
        "Reset Grid",
        ShortcutCategory::SceneView,
        ShortcutAction::ResetGrid,
        ShortcutChord::shift(ShortcutKey::CloseBracket),
    ),
    desc_scene_ctx(
        "Scene Visibility/Toggle Visibility",
        "Toggle Visibility Selected",
        ShortcutCategory::SceneView,
        ShortcutAction::ToggleVisibilitySelected,
        ShortcutChord::key(ShortcutKey::H),
    ),
    desc_scene_ctx(
        "Scene Visibility/Isolate Selected",
        "Isolate Selected",
        ShortcutCategory::SceneView,
        ShortcutAction::ToggleIsolateSelected,
        ShortcutChord::shift(ShortcutKey::H),
    ),
    desc_scene_ctx(
        "Scene Picking/Toggle Picking",
        "Toggle Picking Selected",
        ShortcutCategory::SceneView,
        ShortcutAction::TogglePickingSelected,
        ShortcutChord::key(ShortcutKey::L),
    ),
];

/// Builds the stable Shortcuts Manager command ID for a dynamic C# `[MenuItem]`.
pub fn menu_item_command_id(menu_path: &str) -> String {
    format!("MenuItem/{menu_path}")
}

/// Persisted custom shortcut profile (`Default` is virtual and read-only).
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct ShortcutProfile {
    pub name: String,
    /// Map from command ID -> `Some(chord)` (custom binding) or `None` (explicitly unbound).
    /// Absent key means "inherit default binding".
    #[serde(default)]
    pub overrides: BTreeMap<String, Option<ShortcutChord>>,
}

/// Persisted store of shortcut profiles (`~/.config/unbound/shortcuts.json`).
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct ShortcutProfileStore {
    #[serde(default = "default_store_version")]
    pub version: u32,
    #[serde(default = "default_active_profile")]
    pub active_profile: String,
    #[serde(default)]
    pub profiles: Vec<ShortcutProfile>,
}

fn default_store_version() -> u32 {
    1
}

fn default_active_profile() -> String {
    DEFAULT_PROFILE_NAME.to_string()
}

impl Default for ShortcutProfileStore {
    fn default() -> Self {
        Self {
            version: 1,
            active_profile: DEFAULT_PROFILE_NAME.to_string(),
            profiles: Vec::new(),
        }
    }
}

impl ShortcutProfileStore {
    pub fn default_path() -> PathBuf {
        crate::theme::unbound_config_dir().join("shortcuts.json")
    }

    /// Loads shortcut profiles from `path`, falling back cleanly to `Default` on missing/corrupt files.
    pub fn load_from(path: &Path) -> Self {
        let Ok(raw) = std::fs::read_to_string(path) else {
            return Self::default();
        };
        let Ok(mut store) = serde_json::from_str::<Self>(&raw) else {
            return Self::default();
        };
        // Sanitize profile list: remove invalid/duplicate names or reserved "Default".
        let mut seen = HashSet::new();
        store.profiles.retain(|p| {
            let trimmed = p.name.trim();
            if trimmed.is_empty() || trimmed.eq_ignore_ascii_case(DEFAULT_PROFILE_NAME) {
                return false;
            }
            seen.insert(trimmed.to_ascii_lowercase())
        });
        if store.active_profile != DEFAULT_PROFILE_NAME
            && !store
                .profiles
                .iter()
                .any(|p| p.name == store.active_profile)
        {
            store.active_profile = DEFAULT_PROFILE_NAME.to_string();
        }
        store
    }

    pub fn load_default() -> Self {
        Self::load_from(&Self::default_path())
    }

    pub fn save_to(&self, path: &Path) -> anyhow::Result<()> {
        let text = serde_json::to_string_pretty(self)?;
        crate::theme::write_file_atomic(path, text.as_bytes())?;
        Ok(())
    }

    pub fn save_default(&self) -> anyhow::Result<()> {
        self.save_to(&Self::default_path())
    }

    pub fn is_default_active(&self) -> bool {
        self.active_profile == DEFAULT_PROFILE_NAME
    }

    pub fn profile_names(&self) -> Vec<String> {
        let mut names = Vec::with_capacity(self.profiles.len() + 1);
        names.push(DEFAULT_PROFILE_NAME.to_string());
        for p in &self.profiles {
            names.push(p.name.clone());
        }
        names
    }

    pub fn active_overrides(&self) -> Option<&BTreeMap<String, Option<ShortcutChord>>> {
        if self.is_default_active() {
            return None;
        }
        self.profiles
            .iter()
            .find(|p| p.name == self.active_profile)
            .map(|p| &p.overrides)
    }

    fn active_profile_mut(&mut self) -> Option<&mut ShortcutProfile> {
        if self.is_default_active() {
            return None;
        }
        let name = self.active_profile.clone();
        self.profiles.iter_mut().find(|p| p.name == name)
    }

    pub fn set_active_profile(&mut self, name: &str) -> bool {
        if name == DEFAULT_PROFILE_NAME || self.profiles.iter().any(|p| p.name == name) {
            self.active_profile = name.to_string();
            true
        } else {
            false
        }
    }

    pub fn create_profile(&mut self, raw_name: &str) -> Result<String, String> {
        let clean = sanitize_profile_name(raw_name)?;
        if self
            .profiles
            .iter()
            .any(|p| p.name.eq_ignore_ascii_case(&clean))
        {
            return Err(format!("Profile '{clean}' already exists."));
        }
        self.profiles.push(ShortcutProfile {
            name: clean.clone(),
            overrides: BTreeMap::new(),
        });
        self.active_profile = clean.clone();
        Ok(clean)
    }

    pub fn duplicate_profile(
        &mut self,
        source_name: &str,
        raw_new_name: &str,
    ) -> Result<String, String> {
        let clean = sanitize_profile_name(raw_new_name)?;
        if self
            .profiles
            .iter()
            .any(|p| p.name.eq_ignore_ascii_case(&clean))
        {
            return Err(format!("Profile '{clean}' already exists."));
        }
        let overrides = if source_name == DEFAULT_PROFILE_NAME {
            BTreeMap::new()
        } else {
            self.profiles
                .iter()
                .find(|p| p.name == source_name)
                .map(|p| p.overrides.clone())
                .unwrap_or_default()
        };
        self.profiles.push(ShortcutProfile {
            name: clean.clone(),
            overrides,
        });
        self.active_profile = clean.clone();
        Ok(clean)
    }

    pub fn rename_profile(&mut self, old_name: &str, raw_new_name: &str) -> Result<String, String> {
        if old_name == DEFAULT_PROFILE_NAME {
            return Err("Cannot rename the built-in Default profile.".into());
        }
        let clean = sanitize_profile_name(raw_new_name)?;
        if self
            .profiles
            .iter()
            .any(|p| p.name != old_name && p.name.eq_ignore_ascii_case(&clean))
        {
            return Err(format!("Profile '{clean}' already exists."));
        }
        let Some(profile) = self.profiles.iter_mut().find(|p| p.name == old_name) else {
            return Err(format!("Profile '{old_name}' not found."));
        };
        profile.name = clean.clone();
        if self.active_profile == old_name {
            self.active_profile = clean.clone();
        }
        Ok(clean)
    }

    pub fn delete_profile(&mut self, name: &str) -> Result<(), String> {
        if name == DEFAULT_PROFILE_NAME {
            return Err("Cannot delete the built-in Default profile.".into());
        }
        let prev_len = self.profiles.len();
        self.profiles.retain(|p| p.name != name);
        if self.profiles.len() == prev_len {
            return Err(format!("Profile '{name}' not found."));
        }
        if self.active_profile == name {
            self.active_profile = DEFAULT_PROFILE_NAME.to_string();
        }
        Ok(())
    }

    /// Generates a unique editable profile name if the user starts editing while on `Default`.
    pub fn ensure_editable_profile(&mut self) -> String {
        if !self.is_default_active() {
            return self.active_profile.clone();
        }
        let mut candidate = "Custom".to_string();
        let mut suffix = 2u32;
        while self
            .profiles
            .iter()
            .any(|p| p.name.eq_ignore_ascii_case(&candidate))
        {
            candidate = format!("Custom {suffix}");
            suffix += 1;
        }
        let _ = self.create_profile(&candidate);
        candidate
    }

    /// Sets or removes a binding in the active profile (auto-creating a Custom profile if
    /// currently on read-only `Default`). Passing `chord == default_chord` clears the override.
    pub fn set_binding(
        &mut self,
        command_id: &str,
        chord: Option<ShortcutChord>,
        default_chord: Option<ShortcutChord>,
    ) {
        let normalized_chord = chord.map(ShortcutChord::normalized);
        let normalized_default = default_chord.map(ShortcutChord::normalized);
        if self.is_default_active() && normalized_chord == normalized_default {
            return;
        }
        self.ensure_editable_profile();
        if let Some(profile) = self.active_profile_mut() {
            if normalized_chord == normalized_default {
                profile.overrides.remove(command_id);
            } else {
                profile
                    .overrides
                    .insert(command_id.to_string(), normalized_chord);
            }
        }
    }

    pub fn reset_binding(&mut self, command_id: &str) {
        if let Some(profile) = self.active_profile_mut() {
            profile.overrides.remove(command_id);
        }
    }

    pub fn reset_active_profile(&mut self) {
        if let Some(profile) = self.active_profile_mut() {
            profile.overrides.clear();
        }
    }

    pub fn effective_chord(
        &self,
        command_id: &str,
        default_chord: Option<ShortcutChord>,
    ) -> Option<ShortcutChord> {
        if let Some(overrides) = self.active_overrides()
            && let Some(overridden) = overrides.get(command_id)
        {
            return overridden.map(ShortcutChord::normalized);
        }
        default_chord.map(ShortcutChord::normalized)
    }

    pub fn is_overridden(&self, command_id: &str) -> bool {
        self.active_overrides()
            .is_some_and(|m| m.contains_key(command_id))
    }
}

fn sanitize_profile_name(raw: &str) -> Result<String, String> {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return Err("Profile name cannot be empty.".into());
    }
    if trimmed.eq_ignore_ascii_case(DEFAULT_PROFILE_NAME) {
        return Err("Profile name 'Default' is reserved.".into());
    }
    if trimmed.chars().any(|c| c.is_control()) {
        return Err("Profile name contains invalid control characters.".into());
    }
    Ok(trimmed.chars().take(48).collect())
}

/// Information about a command colliding with a proposed or active shortcut chord.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ShortcutConflict {
    pub command_id: String,
    pub display_name: String,
    pub category: ShortcutCategory,
    pub scope: ShortcutScope,
    pub default_chord: Option<ShortcutChord>,
}

/// Unified command entry for the Shortcuts Manager table and visual keyboard tooltip.
#[derive(Clone, Debug)]
pub struct ShortcutCommandEntry {
    pub command_id: String,
    pub display_name: String,
    pub category: ShortcutCategory,
    pub scope: ShortcutScope,
    pub default_chord: Option<ShortcutChord>,
    pub active_chord: Option<ShortcutChord>,
    pub active_display: String,
    /// Pre-lowercased search string so filtering in Shortcuts Manager performs zero per-frame allocs.
    pub search_haystack: String,
    pub is_modified: bool,
    pub is_conflicting: bool,
    pub menu_index: Option<usize>,
}

/// Single compiled entry in the zero-allocation runtime dispatch table.
#[derive(Clone, Copy, Debug)]
struct CompiledBinding {
    chord: ShortcutChord,
    action: ShortcutAction,
    allow_in_play_mode: bool,
    suppress_on_rmb: bool,
    requires_hierarchy_focus: bool,
}

/// Precompiled zero-allocation shortcut lookup table built from the active `ShortcutProfile`
/// and current dynamic `[MenuItem]` list. Rebuilt only on profile switch, binding edit, or
/// dynamic menu refresh.
#[derive(Clone, Debug)]
pub struct CompiledShortcutMap {
    /// Play-mode-safe modified global bindings checked before `wants_text || game_owns_input`.
    play_global_bindings: Vec<CompiledBinding>,
    /// Modified chords (cmd/alt/ctrl) checked before single-key/RMB suppression.
    modified_bindings: Vec<CompiledBinding>,
    /// Unmodified & Shift-only non-RMB-suppressed bindings (Delete, F2, Esc, Shift+Space).
    plain_global_bindings: Vec<CompiledBinding>,
    /// Unmodified & Shift-only scene/tool bindings suppressed when `rmb_held`.
    rmb_suppressed_bindings: Vec<CompiledBinding>,
    /// Pre-formatted menu display strings indexed by `BUILTIN_SHORTCUTS` position (`O(1)` `&str`).
    builtin_display_hints: Vec<String>,
    /// Pre-formatted `"Display Name (Shortcut)"` tooltips indexed by `BUILTIN_SHORTCUTS` position
    /// so `chrome::show_toolbar` performs zero per-frame `String` allocations.
    builtin_tooltips: Vec<String>,
    /// Pre-formatted `"Search   <shortcut>"` toolbar label for zero per-frame allocations.
    toolbar_search_label: String,
    /// Pre-formatted menu display strings for overridden dynamic `[MenuItem]`s (keyed by menu path).
    menu_display_overrides: HashMap<String, String>,
    /// Pre-computed unified command entries for the Shortcuts Manager UI & keyboard map.
    entries: Vec<ShortcutCommandEntry>,
    /// Pre-computed set of command IDs currently involved in a chord conflict.
    conflicting_ids: HashSet<String>,
    /// Revision counter bumped on every recompile.
    pub revision: u64,
}

impl Default for CompiledShortcutMap {
    fn default() -> Self {
        Self::compile(&ShortcutProfileStore::default(), &[])
    }
}

impl CompiledShortcutMap {
    /// Returns a lazily cached compiled map for the immutable built-in `Default` profile.
    pub fn default_map() -> &'static Self {
        static DEFAULT: OnceLock<CompiledShortcutMap> = OnceLock::new();
        DEFAULT.get_or_init(|| Self::compile(&ShortcutProfileStore::default(), &[]))
    }

    /// Compiles `store`'s active profile + `dynamic_menus` into a flat, zero-alloc lookup table.
    pub fn compile(store: &ShortcutProfileStore, dynamic_menus: &[DynamicMenuItem]) -> Self {
        let mut map = Self {
            play_global_bindings: Vec::with_capacity(8),
            modified_bindings: Vec::with_capacity(48),
            plain_global_bindings: Vec::with_capacity(8),
            rmb_suppressed_bindings: Vec::with_capacity(32),
            builtin_display_hints: Vec::with_capacity(BUILTIN_SHORTCUTS.len()),
            builtin_tooltips: Vec::with_capacity(BUILTIN_SHORTCUTS.len()),
            toolbar_search_label: String::new(),
            menu_display_overrides: HashMap::new(),
            entries: Vec::with_capacity(BUILTIN_SHORTCUTS.len() + dynamic_menus.len()),
            conflicting_ids: HashSet::new(),
            revision: 1,
        };
        map.rebuild(store, dynamic_menus);
        map
    }

    /// Rebuilds the compiled lookup tables in place (only called on edit / profile switch / menu reload).
    pub fn rebuild(&mut self, store: &ShortcutProfileStore, dynamic_menus: &[DynamicMenuItem]) {
        self.play_global_bindings.clear();
        self.modified_bindings.clear();
        self.plain_global_bindings.clear();
        self.rmb_suppressed_bindings.clear();
        self.builtin_display_hints.clear();
        self.builtin_tooltips.clear();
        self.menu_display_overrides.clear();
        self.entries.clear();
        self.conflicting_ids.clear();

        let overrides = store.active_overrides();
        let mut claimed_active_chords: HashSet<ShortcutChord> =
            HashSet::with_capacity(BUILTIN_SHORTCUTS.len() + dynamic_menus.len());
        let mut pending_alt_bindings: Vec<CompiledBinding> = Vec::with_capacity(4);

        // 1. Built-in shortcuts
        for desc in BUILTIN_SHORTCUTS {
            let custom = overrides.and_then(|m| m.get(desc.id));
            let active_chord = match custom {
                Some(overridden) => overridden.map(ShortcutChord::normalized),
                None => desc.default_chord.map(ShortcutChord::normalized),
            };
            let display = active_chord
                .map(ShortcutChord::format_display)
                .unwrap_or_default();
            self.builtin_display_hints.push(display.clone());
            let tooltip = if display.is_empty() {
                desc.display_name.to_string()
            } else {
                format!("{} ({display})", desc.display_name)
            };
            self.builtin_tooltips.push(tooltip);

            if let Some(chord) = active_chord {
                claimed_active_chords.insert(chord.normalized());
                self.push_compiled(CompiledBinding {
                    chord,
                    action: desc.action,
                    allow_in_play_mode: desc.allow_in_play_mode,
                    suppress_on_rmb: desc.suppress_on_rmb && !chord.has_non_shift_modifier(),
                    requires_hierarchy_focus: false,
                });
            }

            // Defer alt default chords until all active chords (including user overrides and
            // dynamic `[MenuItem]`s) are collected so a hidden alt chord never silently hijacks
            // an explicit user binding.
            if custom.is_none()
                && let Some(alt_chord) = desc.alt_default_chord
                && (!desc.alt_macos_only || cfg!(target_os = "macos"))
            {
                let norm = alt_chord.normalized();
                pending_alt_bindings.push(CompiledBinding {
                    chord: norm,
                    action: desc.action,
                    allow_in_play_mode: desc.allow_in_play_mode,
                    suppress_on_rmb: desc.suppress_on_rmb && !norm.has_non_shift_modifier(),
                    requires_hierarchy_focus: desc.alt_requires_hierarchy_focus,
                });
            }

            let search_haystack = format!(
                "{} {} {} {}",
                desc.display_name.to_ascii_lowercase(),
                desc.id.to_ascii_lowercase(),
                display.to_ascii_lowercase(),
                desc.category.display_name().to_ascii_lowercase()
            );
            self.entries.push(ShortcutCommandEntry {
                command_id: desc.id.to_string(),
                display_name: desc.display_name.to_string(),
                category: desc.category,
                scope: desc.scope,
                default_chord: desc.default_chord.map(ShortcutChord::normalized),
                active_chord,
                active_display: display,
                search_haystack,
                is_modified: custom.is_some(),
                is_conflicting: false,
                menu_index: None,
            });
        }

        // Precompute toolbar Quick Search label once per recompile (zero per-frame alloc).
        let search_hint = self.display_hint(ShortcutAction::OpenQuickSearch);
        self.toolbar_search_label = if search_hint.is_empty() {
            "Search".to_string()
        } else {
            format!("Search   {search_hint}")
        };

        // 2. Dynamic C# `[MenuItem]` shortcuts
        for (idx, item) in dynamic_menus.iter().enumerate() {
            if item.is_builtin {
                continue;
            }
            let cmd_id = menu_item_command_id(&item.path);
            let default_chord = if item.shortcut_key != 0 {
                ShortcutChord::from_menu_shortcut(item.shortcut_modifiers, item.shortcut_key)
            } else {
                None
            };
            let custom = overrides.and_then(|m| m.get(&cmd_id));
            let active_chord = match custom {
                Some(overridden) => overridden.map(ShortcutChord::normalized),
                None => default_chord,
            };
            let display = active_chord
                .map(ShortcutChord::format_display)
                .unwrap_or_default();
            if custom.is_some() {
                self.menu_display_overrides
                    .insert(item.path.clone(), display.clone());
            }
            if item.enabled
                && let Some(chord) = active_chord
            {
                claimed_active_chords.insert(chord.normalized());
                let is_single_or_shift = !chord.has_non_shift_modifier();
                self.push_compiled(CompiledBinding {
                    chord,
                    action: ShortcutAction::ExecuteDynamicMenu(idx),
                    allow_in_play_mode: false,
                    suppress_on_rmb: is_single_or_shift,
                    requires_hierarchy_focus: false,
                });
            }
            let search_haystack = format!(
                "{} {} {} menuitem",
                item.path.to_ascii_lowercase(),
                cmd_id.to_ascii_lowercase(),
                display.to_ascii_lowercase(),
            );
            self.entries.push(ShortcutCommandEntry {
                command_id: cmd_id,
                display_name: item.path.clone(),
                category: ShortcutCategory::MenuItem,
                scope: ShortcutScope::Global,
                default_chord,
                active_chord,
                active_display: display,
                search_haystack,
                is_modified: custom.is_some(),
                is_conflicting: false,
                menu_index: Some(idx),
            });
        }

        // Emit alt default chords only when no active binding claimed that chord.
        for alt_binding in pending_alt_bindings {
            if !claimed_active_chords.contains(&alt_binding.chord.normalized()) {
                self.push_compiled(alt_binding);
            }
        }

        // 3. Precompute chord conflicts across all active entries
        let mut by_chord: HashMap<ShortcutChord, Vec<usize>> = HashMap::new();
        for (idx, entry) in self.entries.iter().enumerate() {
            if let Some(chord) = entry.active_chord {
                by_chord.entry(chord.normalized()).or_default().push(idx);
            }
        }
        for indices in by_chord.values() {
            if indices.len() > 1 {
                for &idx in indices {
                    self.entries[idx].is_conflicting = true;
                    self.conflicting_ids
                        .insert(self.entries[idx].command_id.clone());
                }
            }
        }

        self.revision = self.revision.wrapping_add(1);
    }

    fn push_compiled(&mut self, binding: CompiledBinding) {
        if binding.allow_in_play_mode && binding.chord.has_non_shift_modifier() {
            self.play_global_bindings.push(binding);
        } else if binding.chord.has_non_shift_modifier() {
            self.modified_bindings.push(binding);
        } else if binding.suppress_on_rmb {
            self.rmb_suppressed_bindings.push(binding);
        } else {
            self.plain_global_bindings.push(binding);
        }
    }

    /// Evaluates editor shortcuts for the current frame with ZERO heap allocations when reusing `out`.
    pub fn collect_into(
        &self,
        ctx: &Context,
        rmb_held: bool,
        hierarchy_focused: bool,
        game_owns_input: bool,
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

                // 1. Play-mode-safe modified global chords (always active)
                if let Some(action) = match_bucket(
                    &self.play_global_bindings,
                    *key,
                    *modifiers,
                    hierarchy_focused,
                ) {
                    out.push(action);
                    continue;
                }

                // Everything below is suppressed while typing in any text widget or while
                // Game View owns keyboard input in Play Mode.
                if wants_text || game_owns_input {
                    continue;
                }

                // 2. Modified chords (Cmd/Ctrl/Alt)
                if let Some(action) =
                    match_bucket(&self.modified_bindings, *key, *modifiers, hierarchy_focused)
                {
                    out.push(action);
                    continue;
                }

                // 3. Unmodified / Shift-only global bindings (Delete, F2, Esc, Shift+Space)
                if let Some(action) = match_bucket(
                    &self.plain_global_bindings,
                    *key,
                    *modifiers,
                    hierarchy_focused,
                ) {
                    out.push(action);
                    continue;
                }

                // 4. Single-key & Shift-only Scene/Tool bindings (suppressed during RMB flythrough)
                if !rmb_held
                    && let Some(action) = match_bucket(
                        &self.rmb_suppressed_bindings,
                        *key,
                        *modifiers,
                        hierarchy_focused,
                    )
                {
                    out.push(action);
                }
            }
        });
    }

    /// Zero-allocation `O(1)` lookup of the formatted menu shortcut hint for a built-in action.
    pub fn display_hint(&self, action: ShortcutAction) -> &str {
        if let Some(idx) = builtin_index_for_action(action) {
            self.builtin_display_hints
                .get(idx)
                .map(String::as_str)
                .unwrap_or("")
        } else {
            ""
        }
    }

    /// Zero-allocation `O(1)` lookup of the pre-formatted `"Name (Shortcut)"` tooltip for toolbar controls.
    pub fn display_tooltip(&self, action: ShortcutAction) -> &str {
        if let Some(idx) = builtin_index_for_action(action) {
            self.builtin_tooltips
                .get(idx)
                .map(String::as_str)
                .unwrap_or("")
        } else {
            ""
        }
    }

    /// Zero-allocation pre-formatted `"Search   <shortcut>"` label for the main toolbar.
    pub fn toolbar_search_label(&self) -> &str {
        self.toolbar_search_label.as_str()
    }

    /// Computes visual keyboard status for every bound key in a single `O(N)` pass over `entries`,
    /// avoiding repeated per-keycap linear scans when painting the ANSI keyboard map.
    pub fn compute_key_statuses(
        &self,
        cmd: bool,
        shift: bool,
        alt: bool,
        ctrl: bool,
    ) -> HashMap<ShortcutKey, KeyVisualStatus> {
        let mut counts: HashMap<ShortcutKey, (usize, bool, bool)> = HashMap::new();
        for entry in &self.entries {
            if let Some(chord) = entry.active_chord
                && chord.matches_modifier_filter(cmd, shift, alt, ctrl)
            {
                let slot = counts.entry(chord.key).or_insert((0, false, false));
                slot.0 += 1;
                if entry.scope == ShortcutScope::Global {
                    slot.1 = true;
                }
                if entry.is_conflicting {
                    slot.2 = true;
                }
            }
        }
        counts
            .into_iter()
            .map(|(key, (count, any_global, any_conflict))| {
                let status = if count > 1 || any_conflict {
                    KeyVisualStatus::Conflict
                } else if any_global {
                    KeyVisualStatus::Global
                } else {
                    KeyVisualStatus::Contextual
                };
                (key, status)
            })
            .collect()
    }

    /// Zero-allocation lookup of the formatted shortcut hint for a dynamic `[MenuItem]`.
    pub fn menu_display_hint<'a>(&'a self, menu_path: &str, default_display: &'a str) -> &'a str {
        self.menu_display_overrides
            .get(menu_path)
            .map(String::as_str)
            .unwrap_or(default_display)
    }

    pub fn entries(&self) -> &[ShortcutCommandEntry] {
        &self.entries
    }

    pub fn conflict_count(&self) -> usize {
        self.conflicting_ids.len()
    }

    /// Returns the visual keyboard map status (Unbound / Global / Contextual / Conflict) for a
    /// key under the currently toggled modifier pills.
    pub fn key_visual_status(
        &self,
        key: ShortcutKey,
        cmd: bool,
        shift: bool,
        alt: bool,
        ctrl: bool,
    ) -> KeyVisualStatus {
        let mut count = 0usize;
        let mut any_global = false;
        let mut any_conflict = false;
        for entry in &self.entries {
            if let Some(chord) = entry.active_chord
                && chord.key == key
                && chord.matches_modifier_filter(cmd, shift, alt, ctrl)
            {
                count += 1;
                if entry.scope == ShortcutScope::Global {
                    any_global = true;
                }
                if entry.is_conflicting {
                    any_conflict = true;
                }
            }
        }
        if count == 0 {
            KeyVisualStatus::Unbound
        } else if count > 1 || any_conflict {
            KeyVisualStatus::Conflict
        } else if any_global {
            KeyVisualStatus::Global
        } else {
            KeyVisualStatus::Contextual
        }
    }

    /// Collects all commands bound to `(key, modifiers)` for hover tooltips or key filtering.
    pub fn commands_for_key(
        &self,
        key: ShortcutKey,
        cmd: bool,
        shift: bool,
        alt: bool,
        ctrl: bool,
    ) -> Vec<&ShortcutCommandEntry> {
        self.entries
            .iter()
            .filter(|e| {
                e.active_chord.is_some_and(|c| {
                    c.key == key && c.matches_modifier_filter(cmd, shift, alt, ctrl)
                })
            })
            .collect()
    }

    /// Detects any commands other than `target_command_id` currently bound to `proposed_chord`.
    pub fn detect_conflicts(
        &self,
        target_command_id: &str,
        proposed_chord: ShortcutChord,
    ) -> Vec<ShortcutConflict> {
        let norm = proposed_chord.normalized();
        self.entries
            .iter()
            .filter(|e| {
                e.command_id != target_command_id
                    && e.active_chord.map(ShortcutChord::normalized) == Some(norm)
            })
            .map(|e| ShortcutConflict {
                command_id: e.command_id.clone(),
                display_name: e.display_name.clone(),
                category: e.category,
                scope: e.scope,
                default_chord: e.default_chord,
            })
            .collect()
    }
}

fn match_bucket(
    bucket: &[CompiledBinding],
    key: Key,
    modifiers: egui::Modifiers,
    hierarchy_focused: bool,
) -> Option<ShortcutAction> {
    for b in bucket {
        if b.requires_hierarchy_focus && !hierarchy_focused {
            continue;
        }
        if b.chord.matches_event(key, modifiers) {
            return Some(b.action);
        }
    }
    None
}

fn builtin_index_for_action(action: ShortcutAction) -> Option<usize> {
    BUILTIN_SHORTCUTS.iter().position(|d| d.action == action)
}

/// Evaluates Unity 6000.0 editor shortcuts for the current frame using the default profile,
/// appending into `out` (zero heap allocations when reusing a scratch `Vec`).
pub fn collect_shortcuts_into(
    ctx: &Context,
    rmb_held: bool,
    hierarchy_focused: bool,
    game_owns_input: bool,
    dynamic_menus: &[DynamicMenuItem],
    out: &mut Vec<ShortcutAction>,
) {
    if dynamic_menus.is_empty() {
        CompiledShortcutMap::default_map().collect_into(
            ctx,
            rmb_held,
            hierarchy_focused,
            game_owns_input,
            out,
        );
    } else {
        let compiled =
            CompiledShortcutMap::compile(&ShortcutProfileStore::default(), dynamic_menus);
        compiled.collect_into(ctx, rmb_held, hierarchy_focused, game_owns_input, out);
    }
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

/// Checks whether a parsed binary `[MenuItem]` shortcut chord matches an `egui` key event.
pub fn menu_chord_matches(
    shortcut_modifiers: u8,
    shortcut_key: u16,
    key: Key,
    modifiers: egui::Modifiers,
) -> bool {
    let Some(chord) = ShortcutChord::from_menu_shortcut(shortcut_modifiers, shortcut_key) else {
        return false;
    };
    chord.matches_event(key, modifiers)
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
    ShortcutChord::from_menu_shortcut(modifiers, key_code)
        .map(ShortcutChord::format_display)
        .unwrap_or_default()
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

    fn run_chords_with_map(
        map: &CompiledShortcutMap,
        events: Vec<egui::Event>,
        rmb_held: bool,
        hierarchy_focused: bool,
        game_owns_input: bool,
    ) -> Vec<ShortcutAction> {
        let mut all = Vec::new();
        let mut scratch = Vec::new();
        for ev in events {
            let ctx = Context::default();
            let raw = egui::RawInput {
                events: vec![ev],
                ..Default::default()
            };
            ctx.begin_pass(raw);
            map.collect_into(
                &ctx,
                rmb_held,
                hierarchy_focused,
                game_owns_input,
                &mut scratch,
            );
            let mut out = ctx.end_pass();
            out.textures_delta.clear();
            all.extend_from_slice(&scratch);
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

    #[test]
    fn profile_lifecycle_rebind_conflict_reassignment_and_dispatch() {
        let mut store = ShortcutProfileStore::default();
        assert!(store.is_default_active());
        assert!(store.delete_profile(DEFAULT_PROFILE_NAME).is_err());
        assert!(store.rename_profile(DEFAULT_PROFILE_NAME, "Foo").is_err());

        // Create, duplicate, rename, delete
        assert_eq!(store.create_profile("Blender-ish").unwrap(), "Blender-ish");
        assert_eq!(store.active_profile, "Blender-ish");
        // Rebind Move Tool from W -> G
        store.set_binding(
            "Tools/Move",
            Some(ShortcutChord::key(ShortcutKey::G)),
            Some(ShortcutChord::key(ShortcutKey::W)),
        );
        let compiled = CompiledShortcutMap::compile(&store, &[]);
        assert_eq!(
            compiled.display_hint(ShortcutAction::SetTool(EditorTool::Move)),
            "G"
        );

        // Verify W no longer fires Move Tool and G now fires Move Tool
        let fired = run_chords_with_map(
            &compiled,
            vec![
                key_event(Key::W, egui::Modifiers::NONE),
                key_event(Key::G, egui::Modifiers::NONE),
            ],
            false,
            false,
            false,
        );
        assert_eq!(fired, vec![ShortcutAction::SetTool(EditorTool::Move)]);

        // Conflict detection: binding Rotate Tool to G detects Tools/Move
        let conflicts =
            compiled.detect_conflicts("Tools/Rotate", ShortcutChord::key(ShortcutKey::G));
        assert_eq!(conflicts.len(), 1);
        assert_eq!(conflicts[0].command_id, "Tools/Move");

        // Create Conflict -> both show conflicting and keyboard key status is Conflict
        store.set_binding(
            "Tools/Rotate",
            Some(ShortcutChord::key(ShortcutKey::G)),
            Some(ShortcutChord::key(ShortcutKey::E)),
        );
        let conflicted = CompiledShortcutMap::compile(&store, &[]);
        assert_eq!(conflicted.conflict_count(), 2);
        assert_eq!(
            conflicted.key_visual_status(ShortcutKey::G, false, false, false, false),
            KeyVisualStatus::Conflict
        );

        // Reassign: unbind conflicting Tools/Move, leaving only Tools/Rotate on G
        store.set_binding("Tools/Move", None, Some(ShortcutChord::key(ShortcutKey::W)));
        let reassigned = CompiledShortcutMap::compile(&store, &[]);
        assert_eq!(reassigned.conflict_count(), 0);
        assert_eq!(
            reassigned.display_hint(ShortcutAction::SetTool(EditorTool::Move)),
            ""
        );
        assert_eq!(
            reassigned.key_visual_status(ShortcutKey::G, false, false, false, false),
            KeyVisualStatus::Contextual
        );

        // Duplicate preserves overrides
        store.duplicate_profile("Blender-ish", "Artist").unwrap();
        assert_eq!(store.active_profile, "Artist");
        assert!(store.is_overridden("Tools/Rotate"));

        // Rename & Delete
        store.rename_profile("Artist", "Animator").unwrap();
        assert_eq!(store.active_profile, "Animator");
        store.delete_profile("Animator").unwrap();
        assert_eq!(store.active_profile, DEFAULT_PROFILE_NAME);

        // Reset active profile restores defaults
        store.set_active_profile("Blender-ish");
        store.reset_active_profile();
        let reset = CompiledShortcutMap::compile(&store, &[]);
        assert_eq!(
            reset.display_hint(ShortcutAction::SetTool(EditorTool::Move)),
            "W"
        );
    }

    #[test]
    fn custom_binding_overrides_hidden_alt_default_chord_and_noop_default_stays_readonly() {
        // No-op rebind on Default profile must NOT spawn an empty Custom profile.
        let mut store = ShortcutProfileStore::default();
        store.set_binding(
            "Tools/Move",
            Some(ShortcutChord::key(ShortcutKey::W)),
            Some(ShortcutChord::key(ShortcutKey::W)),
        );
        assert!(store.is_default_active());
        assert!(store.profiles.is_empty());

        // Binding Tools/Move to Ctrl+Y must dispatch Tools/Move rather than being hijacked by
        // Redo's alt_default_chord (Ctrl+Y).
        store.set_binding(
            "Tools/Move",
            Some(ShortcutChord::cmd(ShortcutKey::Y)),
            Some(ShortcutChord::key(ShortcutKey::W)),
        );
        let compiled = CompiledShortcutMap::compile(&store, &[]);
        let fired = run_chords_with_map(
            &compiled,
            vec![key_event(Key::Y, egui::Modifiers::COMMAND)],
            false,
            false,
            false,
        );
        assert_eq!(fired, vec![ShortcutAction::SetTool(EditorTool::Move)]);
    }

    #[test]
    fn shortcut_store_persistence_roundtrip_and_corrupt_recovery() {
        let dir =
            std::env::temp_dir().join(format!("unbound_shortcuts_test_{}", std::process::id()));
        let _ = std::fs::create_dir_all(&dir);
        let path = dir.join("shortcuts.json");

        let mut store = ShortcutProfileStore::default();
        store.create_profile("Studio").unwrap();
        store.set_binding(
            "Main Menu/File/Save",
            Some(ShortcutChord::cmd_alt(ShortcutKey::S)),
            Some(ShortcutChord::cmd(ShortcutKey::S)),
        );
        store.save_to(&path).unwrap();

        let loaded = ShortcutProfileStore::load_from(&path);
        assert_eq!(loaded, store);

        // Corrupt JSON gracefully falls back to Default
        std::fs::write(&path, "{not valid json!!!").unwrap();
        let recovered = ShortcutProfileStore::load_from(&path);
        assert_eq!(recovered, ShortcutProfileStore::default());

        let _ = std::fs::remove_dir_all(&dir);
    }
}
