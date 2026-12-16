//! Editor color tokens, 4 built-in themes (`Noir` default, `Slate`, `Classic`, `Light`),
//! Unity semantic accents, JSON theme persistence, and `egui` / `egui_dock` style mapping.

use egui::{
    Color32, CornerRadius, FontData, FontDefinitions, FontFamily, FontId, Margin, Shadow, Stroke,
    Style, TextStyle, Visuals,
};
use serde::{Deserialize, Serialize};
use std::{
    path::{Path, PathBuf},
    sync::Arc,
};

/// Logical sizes shared by the dock and editor controls, independent of display scale.
pub const DIVIDER: f32 = 1.;
pub const LABEL_FONT: f32 = 13.;
pub const BAR_HEIGHT: f32 = 33.;
pub const FIELD_HEIGHT: f32 = 22.;
pub const SETTINGS_RAIL: f32 = 204.;
pub const SETTINGS_BREAKPOINT: f32 = 590.;
pub const FIELD_FONT: f32 = 12.;
pub const PROPERTY_PITCH: f32 = 27.;

pub fn field_text(text: impl Into<String>, theme: &Theme) -> egui::RichText {
    egui::RichText::new(text).size(FIELD_FONT).color(theme.text)
}

/// Built-in editor themes.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum ThemePreset {
    #[default]
    Noir,
    Slate,
    Classic,
    Light,
}

impl ThemePreset {
    pub const ALL: [ThemePreset; 4] = [
        ThemePreset::Noir,
        ThemePreset::Slate,
        ThemePreset::Classic,
        ThemePreset::Light,
    ];

    /// Exact user-facing display name. Note: `Classic` is intentionally named `"Classic"`.
    pub const fn display_name(self) -> &'static str {
        match self {
            ThemePreset::Noir => "Noir",
            ThemePreset::Slate => "Slate",
            ThemePreset::Classic => "Classic",
            ThemePreset::Light => "Light",
        }
    }

    pub fn from_name(name: &str) -> Option<Self> {
        match name.trim().to_ascii_lowercase().as_str() {
            "noir" | "unbound noir" => Some(Self::Noir),
            "slate" | "obsidian slate" => Some(Self::Slate),
            "classic" => Some(Self::Classic),
            "light" | "studio light" => Some(Self::Light),
            _ => None,
        }
    }
}

/// Serializable JSON color theme specification so users can customize and share themes.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct ThemeSpec {
    pub name: String,
    pub dark_mode: bool,
    pub radius: f32,
    pub bg: String,
    pub chrome: String,
    pub panel: String,
    pub panel_alt: String,
    pub elevated: String,
    pub input: String,
    pub hover: String,
    pub selected: String,
    pub selected_strong: String,
    pub border: String,
    pub border_subtle: String,
    pub border_strong: String,
    pub text: String,
    pub text_2: String,
    pub text_3: String,
    pub sem_x: String,
    pub sem_y: String,
    pub sem_z: String,
    pub sem_prefab: String,
    pub sem_prefab_bg: String,
    pub sem_override: String,
    pub sem_play: String,
    pub sem_play_surface: String,
    pub sem_warn: String,
    pub sem_warn_bg: String,
    pub sem_err: String,
    pub sem_err_bg: String,
    pub sem_ok: String,
    pub sem_ok_bg: String,
}

impl ThemeSpec {
    pub fn from_preset(preset: ThemePreset) -> Self {
        match preset {
            ThemePreset::Noir => Self {
                name: "Noir".into(),
                dark_mode: true,
                radius: 6.0,
                bg: "#13161B".into(),
                chrome: "#232830".into(),
                panel: "#1B1F25".into(),
                panel_alt: "#262C34".into(),
                elevated: "#303741".into(),
                input: "#14181E".into(),
                hover: "#FFFFFF0F".into(),
                selected: "#233F60".into(),
                selected_strong: "#254972".into(),
                border: "#353C46".into(),
                border_subtle: "#282E36".into(),
                border_strong: "#424B58".into(),
                text: "#E2E7EF".into(),
                text_2: "#C2CBD7".into(),
                text_3: "#A2ADBC".into(),
                sem_x: "#E5484D".into(),
                sem_y: "#30A46C".into(),
                sem_z: "#3B82F6".into(),
                sem_prefab: "#83BAFF".into(),
                sem_prefab_bg: "#63A4FF1A".into(),
                sem_override: "#63A4FF".into(),
                sem_play: "#3B82F6".into(),
                sem_play_surface: "#3B82F626".into(),
                sem_warn: "#EDBD71".into(),
                sem_warn_bg: "#F5A6231F".into(),
                sem_err: "#FA9188".into(),
                sem_err_bg: "#E5484D21".into(),
                sem_ok: "#72D5B3".into(),
                sem_ok_bg: "#30A46C21".into(),
            },
            ThemePreset::Slate => Self {
                name: "Slate".into(),
                dark_mode: true,
                radius: 6.0,
                bg: "#101116".into(),
                chrome: "#15171E".into(),
                panel: "#191B23".into(),
                panel_alt: "#1D2029".into(),
                elevated: "#232733".into(),
                input: "#12141A".into(),
                hover: "#FFFFFF0E".into(),
                selected: "#FFFFFF1A".into(),
                selected_strong: "#FFFFFF29".into(),
                border: "#2A2E3B".into(),
                border_subtle: "#222631".into(),
                border_strong: "#3B4154".into(),
                text: "#F1F3F8".into(),
                text_2: "#9CA3B5".into(),
                text_3: "#666E82".into(),
                sem_x: "#E5484D".into(),
                sem_y: "#30A46C".into(),
                sem_z: "#3B82F6".into(),
                sem_prefab: "#63A4FF".into(),
                sem_prefab_bg: "#63A4FF1A".into(),
                sem_override: "#63A4FF".into(),
                sem_play: "#3B82F6".into(),
                sem_play_surface: "#3B82F626".into(),
                sem_warn: "#F5A623".into(),
                sem_warn_bg: "#F5A6231F".into(),
                sem_err: "#E5484D".into(),
                sem_err_bg: "#E5484D21".into(),
                sem_ok: "#30A46C".into(),
                sem_ok_bg: "#30A46C21".into(),
            },
            ThemePreset::Classic => Self {
                name: "Classic".into(),
                dark_mode: true,
                radius: 4.0,
                bg: "#1F1F1F".into(),
                chrome: "#282828".into(),
                panel: "#383838".into(),
                panel_alt: "#333333".into(),
                elevated: "#424242".into(),
                input: "#2A2A2A".into(),
                hover: "#FFFFFF0F".into(),
                selected: "#2C5D87".into(),
                selected_strong: "#3672A4".into(),
                border: "#222222".into(),
                border_subtle: "#2E2E2E".into(),
                border_strong: "#545454".into(),
                text: "#E6E6E6".into(),
                text_2: "#B8B8B8".into(),
                text_3: "#848484".into(),
                sem_x: "#E5484D".into(),
                sem_y: "#30A46C".into(),
                sem_z: "#3B82F6".into(),
                sem_prefab: "#63A4FF".into(),
                sem_prefab_bg: "#63A4FF1A".into(),
                sem_override: "#63A4FF".into(),
                sem_play: "#3B82F6".into(),
                sem_play_surface: "#3B82F62E".into(),
                sem_warn: "#F5A623".into(),
                sem_warn_bg: "#F5A62324".into(),
                sem_err: "#E5484D".into(),
                sem_err_bg: "#E5484D24".into(),
                sem_ok: "#30A46C".into(),
                sem_ok_bg: "#30A46C24".into(),
            },
            ThemePreset::Light => Self {
                name: "Light".into(),
                dark_mode: false,
                radius: 6.0,
                bg: "#ECECEF".into(),
                chrome: "#F3F3F6".into(),
                panel: "#FFFFFF".into(),
                panel_alt: "#F8F8FA".into(),
                elevated: "#F1F1F5".into(),
                input: "#FFFFFF".into(),
                hover: "#0000000C".into(),
                selected: "#00000014".into(),
                selected_strong: "#00000021".into(),
                border: "#DCDCE2".into(),
                border_subtle: "#E9E9EE".into(),
                border_strong: "#C4C4CE".into(),
                text: "#111114".into(),
                text_2: "#52525C".into(),
                text_3: "#868694".into(),
                sem_x: "#E5484D".into(),
                sem_y: "#30A46C".into(),
                sem_z: "#3B82F6".into(),
                sem_prefab: "#1D6CE0".into(),
                sem_prefab_bg: "#1D6CE01A".into(),
                sem_override: "#1D6CE0".into(),
                sem_play: "#2563EB".into(),
                sem_play_surface: "#2563EB24".into(),
                sem_warn: "#B77300".into(),
                sem_warn_bg: "#F5A62329".into(),
                sem_err: "#C92A2A".into(),
                sem_err_bg: "#E5484D1F".into(),
                sem_ok: "#1F8352".into(),
                sem_ok_bg: "#30A46C21".into(),
            },
        }
    }

    pub fn load_from_file(path: &Path) -> anyhow::Result<Self> {
        let raw = std::fs::read_to_string(path)?;
        let spec: Self = serde_json::from_str(&raw)?;
        Ok(spec)
    }

    pub fn save_to_file(&self, path: &Path) -> anyhow::Result<()> {
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let text = serde_json::to_string_pretty(self)?;
        std::fs::write(path, text)?;
        Ok(())
    }

    pub fn default_config_dir() -> PathBuf {
        #[cfg(target_os = "windows")]
        {
            if let Ok(appdata) = std::env::var("APPDATA")
                && !appdata.is_empty()
            {
                return PathBuf::from(appdata).join("unbound-editor");
            }
        }
        if let Ok(xdg) = std::env::var("XDG_CONFIG_HOME")
            && !xdg.is_empty()
        {
            return PathBuf::from(xdg).join("unbound-editor");
        }
        if let Ok(home) = std::env::var("HOME")
            && !home.is_empty()
        {
            return PathBuf::from(home).join(".config").join("unbound-editor");
        }
        std::env::temp_dir().join("unbound-editor")
    }
}

/// Platform user config directory for Unbound (`~/.config/unbound`, `~/Library/Application Support/unbound`,
/// or `%APPDATA%\unbound`), matching `ProjectsStore::default_path()`.
pub fn unbound_config_dir() -> PathBuf {
    #[cfg(target_os = "macos")]
    {
        if let Ok(home) = std::env::var("HOME")
            && !home.is_empty()
        {
            return PathBuf::from(home)
                .join("Library")
                .join("Application Support")
                .join("unbound");
        }
    }
    #[cfg(target_os = "windows")]
    {
        if let Ok(appdata) = std::env::var("APPDATA")
            && !appdata.is_empty()
        {
            return PathBuf::from(appdata).join("unbound");
        }
    }
    if let Ok(xdg) = std::env::var("XDG_CONFIG_HOME")
        && !xdg.is_empty()
    {
        return PathBuf::from(xdg).join("unbound");
    }
    if let Ok(home) = std::env::var("HOME")
        && !home.is_empty()
    {
        return PathBuf::from(home).join(".config").join("unbound");
    }
    std::env::temp_dir().join("unbound")
}

/// Atomically writes `contents` to `path` via a same-directory temp file + rename so crashes
/// or concurrent reads never observe a partially written JSON config file.
pub fn write_file_atomic(path: &Path, contents: &[u8]) -> std::io::Result<()> {
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let file_name = path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("config");
    let pid = std::process::id();
    let nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.subsec_nanos())
        .unwrap_or(0);
    let tmp_path = path.with_file_name(format!(".{file_name}.tmp.{pid}.{nanos}"));
    std::fs::write(&tmp_path, contents)?;
    match std::fs::rename(&tmp_path, path) {
        Ok(()) => Ok(()),
        Err(err) => {
            // On Windows, `rename` can fail if the target already exists; fall back safely.
            #[cfg(target_os = "windows")]
            {
                let _ = std::fs::remove_file(path);
                if std::fs::rename(&tmp_path, path).is_ok() {
                    return Ok(());
                }
            }
            let _ = std::fs::remove_file(&tmp_path);
            Err(err)
        }
    }
}

/// Resolved runtime color palette for zero-allocation per-frame drawing.
#[derive(Clone, Debug)]
pub struct Theme {
    pub preset: Option<ThemePreset>,
    pub spec: Arc<ThemeSpec>,
    pub dark_mode: bool,
    pub radius: f32,
    pub bg: Color32,
    pub chrome: Color32,
    pub panel: Color32,
    pub panel_alt: Color32,
    pub elevated: Color32,
    pub input: Color32,
    pub hover: Color32,
    pub selected: Color32,
    pub selected_strong: Color32,
    pub border: Color32,
    pub border_subtle: Color32,
    pub border_strong: Color32,
    pub text: Color32,
    pub text_2: Color32,
    pub text_3: Color32,
    pub sem_x: Color32,
    pub sem_y: Color32,
    pub sem_z: Color32,
    pub sem_prefab: Color32,
    pub sem_prefab_bg: Color32,
    pub sem_override: Color32,
    pub sem_play: Color32,
    pub sem_play_surface: Color32,
    pub sem_warn: Color32,
    pub sem_warn_bg: Color32,
    pub sem_err: Color32,
    pub sem_err_bg: Color32,
    pub sem_ok: Color32,
    pub sem_ok_bg: Color32,
}

impl Default for Theme {
    fn default() -> Self {
        Self::from_preset(ThemePreset::Noir)
    }
}

impl Theme {
    pub fn from_preset(preset: ThemePreset) -> Self {
        let mut theme = Self::from_spec(ThemeSpec::from_preset(preset));
        theme.preset = Some(preset);
        theme
    }

    pub fn from_spec(spec: ThemeSpec) -> Self {
        let fallback_dark = ThemeSpec::from_preset(ThemePreset::Noir);
        let c = |s: &str, fb: &str| parse_hex_color(s).or_else(|| parse_hex_color(fb)).unwrap();
        let bg = c(&spec.bg, &fallback_dark.bg);
        let panel = c(&spec.panel, &fallback_dark.panel);
        let hover = blend_over(panel, c(&spec.hover, &fallback_dark.hover));
        let selected = blend_over(panel, c(&spec.selected, &fallback_dark.selected));
        let selected_strong = blend_over(
            panel,
            c(&spec.selected_strong, &fallback_dark.selected_strong),
        );
        let sem_prefab_bg = blend_over(panel, c(&spec.sem_prefab_bg, &fallback_dark.sem_prefab_bg));
        let sem_play_surface = blend_over(
            panel,
            c(&spec.sem_play_surface, &fallback_dark.sem_play_surface),
        );
        let sem_warn_bg = blend_over(panel, c(&spec.sem_warn_bg, &fallback_dark.sem_warn_bg));
        let sem_err_bg = blend_over(panel, c(&spec.sem_err_bg, &fallback_dark.sem_err_bg));
        let sem_ok_bg = blend_over(panel, c(&spec.sem_ok_bg, &fallback_dark.sem_ok_bg));

        Self {
            preset: ThemePreset::from_name(&spec.name),
            dark_mode: spec.dark_mode,
            radius: spec.radius.clamp(2.0, 10.0),
            bg,
            chrome: c(&spec.chrome, &fallback_dark.chrome),
            panel,
            panel_alt: c(&spec.panel_alt, &fallback_dark.panel_alt),
            elevated: c(&spec.elevated, &fallback_dark.elevated),
            input: c(&spec.input, &fallback_dark.input),
            hover,
            selected,
            selected_strong,
            border: c(&spec.border, &fallback_dark.border),
            border_subtle: c(&spec.border_subtle, &fallback_dark.border_subtle),
            border_strong: c(&spec.border_strong, &fallback_dark.border_strong),
            text: c(&spec.text, &fallback_dark.text),
            text_2: c(&spec.text_2, &fallback_dark.text_2),
            text_3: c(&spec.text_3, &fallback_dark.text_3),
            sem_x: c(&spec.sem_x, &fallback_dark.sem_x),
            sem_y: c(&spec.sem_y, &fallback_dark.sem_y),
            sem_z: c(&spec.sem_z, &fallback_dark.sem_z),
            sem_prefab: c(&spec.sem_prefab, &fallback_dark.sem_prefab),
            sem_prefab_bg,
            sem_override: c(&spec.sem_override, &fallback_dark.sem_override),
            sem_play: c(&spec.sem_play, &fallback_dark.sem_play),
            sem_play_surface,
            sem_warn: c(&spec.sem_warn, &fallback_dark.sem_warn),
            sem_warn_bg,
            sem_err: c(&spec.sem_err, &fallback_dark.sem_err),
            sem_err_bg,
            sem_ok: c(&spec.sem_ok, &fallback_dark.sem_ok),
            sem_ok_bg,
            spec: Arc::new(spec),
        }
    }

    pub fn selected_text(&self) -> Color32 {
        if self.dark_mode {
            self.text.lerp_to_gamma(Color32::WHITE, 0.55)
        } else {
            self.text
        }
    }

    pub fn corner_radius(&self) -> CornerRadius {
        CornerRadius::same(self.radius.round() as u8)
    }

    pub fn small_radius(&self) -> CornerRadius {
        CornerRadius::same((self.radius - 2.0).max(2.0).round() as u8)
    }

    pub fn apply_to_egui(&self, ctx: &egui::Context) {
        install_editor_fonts(ctx);

        let mut style = Style::default();
        let mut visuals = if self.dark_mode {
            Visuals::dark()
        } else {
            Visuals::light()
        };

        let r = self.corner_radius();
        let r_sm = self.small_radius();

        visuals.dark_mode = self.dark_mode;
        // Preserve the font's original coverage. Boosting edge alpha thickens small labels.
        visuals.text_options.color_transfer_function = egui::epaint::FontColorTransferFunction::Off;
        visuals.override_text_color = Some(self.text);
        visuals.panel_fill = self.panel;
        visuals.window_fill = self.elevated;
        visuals.extreme_bg_color = self.input;
        visuals.faint_bg_color = self.panel_alt;
        visuals.window_corner_radius = r;
        visuals.menu_corner_radius = r;
        visuals.window_stroke = Stroke::new(1.0, self.border_strong);
        visuals.window_shadow = Shadow {
            offset: [0, 6],
            blur: 18,
            spread: 0,
            color: Color32::from_black_alpha(if self.dark_mode { 110 } else { 40 }),
        };
        visuals.popup_shadow = visuals.window_shadow;
        visuals.selection.bg_fill = self.selected_strong;
        visuals.selection.stroke = Stroke::new(1.0, self.border_strong);
        visuals.hyperlink_color = self.sem_prefab;
        visuals.warn_fg_color = self.sem_warn;
        visuals.error_fg_color = self.sem_err;

        // Non-interactive (separators, labels, backgrounds)
        visuals.widgets.noninteractive.bg_fill = self.panel;
        visuals.widgets.noninteractive.weak_bg_fill = self.panel_alt;
        visuals.widgets.noninteractive.bg_stroke = Stroke::new(1.0, self.border);
        visuals.widgets.noninteractive.fg_stroke = Stroke::new(1.0, self.text_2);
        visuals.widgets.noninteractive.corner_radius = r_sm;

        // Inactive buttons / inputs
        visuals.widgets.inactive.bg_fill = self.elevated;
        visuals.widgets.inactive.weak_bg_fill = self.input;
        visuals.widgets.inactive.bg_stroke = Stroke::new(1.0, self.border);
        visuals.widgets.inactive.fg_stroke = Stroke::new(1.0, self.text);
        visuals.widgets.inactive.corner_radius = r_sm;

        // Hovered
        visuals.widgets.hovered.bg_fill = self.hover;
        visuals.widgets.hovered.weak_bg_fill = self.hover;
        visuals.widgets.hovered.bg_stroke = Stroke::new(1.0, self.border_strong);
        visuals.widgets.hovered.fg_stroke = Stroke::new(1.0, self.text);
        visuals.widgets.hovered.corner_radius = r_sm;
        visuals.widgets.hovered.expansion = 0.0;

        // Active / pressed
        visuals.widgets.active.bg_fill = self.selected_strong;
        visuals.widgets.active.weak_bg_fill = self.selected_strong;
        visuals.widgets.active.bg_stroke = Stroke::new(1.0, self.border_strong);
        visuals.widgets.active.fg_stroke = Stroke::new(1.0, self.text);
        visuals.widgets.active.corner_radius = r_sm;
        visuals.widgets.active.expansion = 0.0;

        // Open popups / combo boxes
        visuals.widgets.open.bg_fill = self.selected;
        visuals.widgets.open.weak_bg_fill = self.selected;
        visuals.widgets.open.bg_stroke = Stroke::new(1.0, self.border_strong);
        visuals.widgets.open.fg_stroke = Stroke::new(1.0, self.text);
        visuals.widgets.open.corner_radius = r_sm;

        style.visuals = visuals;

        style.spacing.item_spacing = egui::vec2(6.0, 4.0);
        style.spacing.button_padding = egui::vec2(8.0, 3.0);
        style.spacing.indent = 14.0;
        style.spacing.interact_size = egui::vec2(32.0, FIELD_HEIGHT);
        style.spacing.slider_width = 110.0;
        style.spacing.combo_width = 110.0;
        style.spacing.window_margin = Margin::same(8);
        style.spacing.menu_margin = Margin::same(4);
        style.spacing.scroll.bar_width = 7.0;
        style.spacing.scroll.bar_inner_margin = 2.0;
        style.spacing.scroll.bar_outer_margin = 2.0;

        style
            .text_styles
            .insert(TextStyle::Small, FontId::proportional(11.0));
        style
            .text_styles
            .insert(TextStyle::Body, FontId::proportional(LABEL_FONT));
        style
            .text_styles
            .insert(TextStyle::Button, FontId::proportional(12.5));
        style
            .text_styles
            .insert(TextStyle::Heading, FontId::proportional(15.0));
        style
            .text_styles
            .insert(TextStyle::Monospace, FontId::monospace(11.5));

        let egui_theme = if self.dark_mode {
            egui::Theme::Dark
        } else {
            egui::Theme::Light
        };
        ctx.set_style_of(egui_theme, style);
        ctx.set_theme(egui_theme);
    }

    pub fn dock_style(&self, base: &Style) -> egui_dock::Style {
        let mut s = egui_dock::Style::from_egui(base);
        s.main_surface_border_stroke = Stroke::new(1.0, self.bg);
        s.dock_area_padding = Some(Margin::symmetric(0, 1));

        s.separator.width = DIVIDER;
        s.separator.extra_interact_width = 5.0;
        s.separator.color_idle = self.bg;
        s.separator.color_hovered = self.border_strong;
        s.separator.color_dragged = self.sem_prefab;

        s.tab_bar.bg_fill = self.chrome;
        s.tab_bar.height = 34.0;
        s.tab_bar.hline_color = self.border_subtle;
        s.tab_bar.inner_margin = Margin {
            right: 28,
            ..Margin::ZERO
        };
        let tab_r = CornerRadius::ZERO;
        s.tab.spacing = 5.;
        s.tab.active.bg_fill = self.panel;
        s.tab.active.text_color = self.text;
        s.tab.active.outline_color = Color32::TRANSPARENT;
        s.tab.active.corner_radius = tab_r;

        s.tab.focused.bg_fill = self.panel_alt;
        s.tab.focused.text_color = self.text;
        s.tab.focused.outline_color = Color32::TRANSPARENT;
        s.tab.focused.corner_radius = tab_r;

        s.tab.inactive.bg_fill = Color32::TRANSPARENT;
        s.tab.inactive.text_color = self.text_2;
        s.tab.inactive.outline_color = Color32::TRANSPARENT;
        s.tab.inactive.corner_radius = tab_r;

        s.tab.hovered.bg_fill = self.hover;
        s.tab.hovered.text_color = self.text_2;
        s.tab.hovered.outline_color = Color32::TRANSPARENT;
        s.tab.hovered.corner_radius = tab_r;

        s.tab.tab_body.bg_fill = self.panel;
        s.tab.tab_body.stroke = Stroke::NONE;
        s.tab.tab_body.inner_margin = Margin::same(0);

        s.overlay.feel = egui_dock::OverlayFeel {
            window_drop_coverage: 0.25,
            center_drop_coverage: 0.25,
            fade_hold_time: 0.08,
            max_preference_time: 0.25,
            ..Default::default()
        };
        s.overlay.selection_color = Color32::from_rgba_unmultiplied(
            self.sem_prefab.r(),
            self.sem_prefab.g(),
            self.sem_prefab.b(),
            52,
        );
        s.overlay.selection_stroke_width = 1.5;
        s
    }
}

/// Installs crisp regular-weight OS system proportional and monospace fonts into `ctx`
/// exactly once per `egui::Context`, preserving egui's built-in fonts as fallbacks so
/// special glyphs never break.
pub fn install_editor_fonts(ctx: &egui::Context) {
    let installed_id = egui::Id::NULL.with("unbound_editor_fonts_installed");
    let already_installed = ctx.data_mut(|d| {
        if d.get_temp::<bool>(installed_id).unwrap_or(false) {
            true
        } else {
            d.insert_temp(installed_id, true);
            false
        }
    });
    if already_installed {
        return;
    }

    #[cfg(target_os = "macos")]
    const PROPORTIONAL_CANDIDATES: &[(&str, u32)] = &[
        ("/System/Library/Fonts/Supplemental/Arial.ttf", 0),
        ("/System/Library/Fonts/HelveticaNeue.ttc", 0),
        ("/System/Library/Fonts/SFNS.ttf", 0),
    ];
    #[cfg(target_os = "macos")]
    const MONOSPACE_CANDIDATES: &[(&str, u32)] = &[
        ("/System/Library/Fonts/SFNSMono.ttf", 0),
        ("/System/Library/Fonts/Menlo.ttc", 0),
    ];

    #[cfg(target_os = "linux")]
    const PROPORTIONAL_CANDIDATES: &[(&str, u32)] = &[
        ("/usr/share/fonts/truetype/inter/Inter-Regular.ttf", 0),
        ("/usr/share/fonts/opentype/inter/Inter-Regular.otf", 0),
        ("/usr/share/fonts/truetype/noto/NotoSans-Regular.ttf", 0),
        (
            "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf",
            0,
        ),
        ("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", 0),
        ("/usr/share/fonts/truetype/ubuntu/Ubuntu-R.ttf", 0),
    ];
    #[cfg(target_os = "linux")]
    const MONOSPACE_CANDIDATES: &[(&str, u32)] = &[
        (
            "/usr/share/fonts/truetype/jetbrains-mono/JetBrainsMono-Regular.ttf",
            0,
        ),
        (
            "/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf",
            0,
        ),
        ("/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf", 0),
    ];

    #[cfg(target_os = "windows")]
    const PROPORTIONAL_CANDIDATES: &[(&str, u32)] = &[("C:\\Windows\\Fonts\\segoeui.ttf", 0)];
    #[cfg(target_os = "windows")]
    const MONOSPACE_CANDIDATES: &[(&str, u32)] = &[("C:\\Windows\\Fonts\\consola.ttf", 0)];

    #[cfg(not(any(target_os = "macos", target_os = "linux", target_os = "windows")))]
    const PROPORTIONAL_CANDIDATES: &[(&str, u32)] = &[];
    #[cfg(not(any(target_os = "macos", target_os = "linux", target_os = "windows")))]
    const MONOSPACE_CANDIDATES: &[(&str, u32)] = &[];

    let mut fonts = FontDefinitions::default();

    if let Some(sans) = load_first_system_font(PROPORTIONAL_CANDIDATES) {
        let key = "unbound_system_sans".to_owned();
        fonts.font_data.insert(key.clone(), Arc::new(sans));
        fonts
            .families
            .entry(FontFamily::Proportional)
            .or_default()
            .insert(0, key);
    }

    #[cfg(target_os = "macos")]
    let bold = load_first_system_font(&[("/System/Library/Fonts/Supplemental/Arial Bold.ttf", 0)]);
    #[cfg(target_os = "linux")]
    let bold = load_first_system_font(&[
        ("/usr/share/fonts/truetype/inter/Inter-SemiBold.ttf", 0),
        ("/usr/share/fonts/truetype/noto/NotoSans-Bold.ttf", 0),
        (
            "/usr/share/fonts/truetype/liberation/LiberationSans-Bold.ttf",
            0,
        ),
    ]);
    #[cfg(target_os = "windows")]
    let bold = load_first_system_font(&[("C:\\Windows\\Fonts\\segoeuib.ttf", 0)]);
    #[cfg(not(any(target_os = "macos", target_os = "linux", target_os = "windows")))]
    let bold: Option<FontData> = None;
    let mut headings = fonts.families[&FontFamily::Proportional].clone();
    if let Some(face) = bold {
        let name = "unbound_bold".to_owned();
        fonts.font_data.insert(name.clone(), Arc::new(face));
        headings.insert(0, name);
    }
    fonts.families.insert(heading_family(), headings);
    if let Some(mono) = load_first_system_font(MONOSPACE_CANDIDATES) {
        let key = "unbound_system_mono".to_owned();
        fonts.font_data.insert(key.clone(), Arc::new(mono));
        fonts
            .families
            .entry(FontFamily::Monospace)
            .or_default()
            .insert(0, key);
    }

    ctx.set_fonts(fonts);
}

pub(crate) fn heading_family() -> FontFamily {
    FontFamily::Name("Editor heading".into())
}
pub fn heading(text: &str) -> egui::RichText {
    egui::RichText::new(text)
        .family(heading_family())
        .size(LABEL_FONT)
}

fn load_first_system_font(candidates: &[(&str, u32)]) -> Option<FontData> {
    for &(path, index) in candidates {
        if let Ok(bytes) = std::fs::read(path)
            && !bytes.is_empty()
        {
            let mut data = FontData::from_owned(bytes);
            data.index = index;
            return Some(data);
        }
    }
    None
}

pub fn parse_hex_color(hex: &str) -> Option<Color32> {
    let s = hex.trim().strip_prefix('#').unwrap_or(hex.trim());
    match s.len() {
        6 => {
            let r = u8::from_str_radix(&s[0..2], 16).ok()?;
            let g = u8::from_str_radix(&s[2..4], 16).ok()?;
            let b = u8::from_str_radix(&s[4..6], 16).ok()?;
            Some(Color32::from_rgb(r, g, b))
        }
        8 => {
            let r = u8::from_str_radix(&s[0..2], 16).ok()?;
            let g = u8::from_str_radix(&s[2..4], 16).ok()?;
            let b = u8::from_str_radix(&s[4..6], 16).ok()?;
            let a = u8::from_str_radix(&s[6..8], 16).ok()?;
            Some(Color32::from_rgba_unmultiplied(r, g, b, a))
        }
        _ => None,
    }
}

fn blend_over(bg: Color32, fg: Color32) -> Color32 {
    if fg.a() == 255 {
        return fg;
    }
    let a = f32::from(fg.a()) / 255.0;
    let inv = 1.0 - a;
    Color32::from_rgb(
        (f32::from(fg.r()) * a + f32::from(bg.r()) * inv).round() as u8,
        (f32::from(fg.g()) * a + f32::from(bg.g()) * inv).round() as u8,
        (f32::from(fg.b()) * a + f32::from(bg.b()) * inv).round() as u8,
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn builtin_themes_have_exact_names_and_valid_colors() {
        assert_eq!(ThemePreset::Noir.display_name(), "Noir");
        assert_eq!(ThemePreset::Slate.display_name(), "Slate");
        assert_eq!(ThemePreset::Classic.display_name(), "Classic");
        assert_eq!(ThemePreset::Light.display_name(), "Light");

        for preset in ThemePreset::ALL {
            let spec = ThemeSpec::from_preset(preset);
            assert_eq!(spec.name, preset.display_name());
            let json = serde_json::to_string(&spec).unwrap();
            let roundtrip: ThemeSpec = serde_json::from_str(&json).unwrap();
            assert_eq!(roundtrip, spec);
            let resolved = Theme::from_preset(preset);
            assert_eq!(resolved.preset, Some(preset));
        }
    }

    #[test]
    fn noir_uses_distinct_dock_panel_field_and_selection_surfaces() {
        let noir = Theme::from_preset(ThemePreset::Noir);
        assert_eq!(noir.bg, Color32::from_rgb(0x13, 0x16, 0x1B));
        assert_eq!(noir.chrome, Color32::from_rgb(0x23, 0x28, 0x30));
        assert_eq!(noir.panel, Color32::from_rgb(0x1B, 0x1F, 0x25));
        assert_eq!(noir.panel_alt, Color32::from_rgb(0x26, 0x2C, 0x34));
        assert_eq!(noir.elevated, Color32::from_rgb(0x30, 0x37, 0x41));
        assert_eq!(noir.input, Color32::from_rgb(0x14, 0x18, 0x1E));
        assert_eq!(noir.selected_strong, Color32::from_rgb(0x25, 0x49, 0x72));
        assert_eq!(noir.border, Color32::from_rgb(0x35, 0x3C, 0x46));
        assert_eq!(noir.text, Color32::from_rgb(0xE2, 0xE7, 0xEF));
        assert_eq!(noir.sem_x, Color32::from_rgb(0xE5, 0x48, 0x4D));
        assert_eq!(noir.sem_y, Color32::from_rgb(0x30, 0xA4, 0x6C));
        assert_eq!(noir.sem_z, Color32::from_rgb(0x3B, 0x82, 0xF6));
        assert_eq!(noir.sem_prefab, Color32::from_rgb(0x83, 0xBA, 0xFF));
    }
}
