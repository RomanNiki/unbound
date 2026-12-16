//! Unity-style upfront "Importing Assets" progress modal rendered natively inside `EditorApp`.
//!
//! Reads live typed state directly from [`PrewarmProgressHandle`] (`Arc<PrewarmProgress>`) via
//! atomic counters and reusable scratch strings — zero JSON serialization and zero per-frame
//! heap allocations in the steady-state poll/render loop.

use crate::theme::Theme;
use egui::{
    Align2, Color32, Context, CornerRadius, FontId, Id, Key, Margin, Order, Rect, RichText, Sense,
    Shadow, Stroke, Ui, vec2,
};
use std::{fmt::Write as _, sync::atomic::Ordering, time::Duration};
use unbound_runtime::prewarm::{PrewarmPhase, PrewarmProgressHandle};

/// Minimum elapsed prewarm duration before displaying the modal so warm launches (0 uncached
/// assets or runs completing under 150 ms) transition into the Editor without flashing an overlay.
pub const DEFAULT_MODAL_SHOW_DELAY: Duration = Duration::from_millis(150);

/// Maximum character budget shown for the current asset path before left-eliding with `"..."`.
const MAX_ASSET_DISPLAY_CHARS: usize = 58;

/// Persistent UI state for the upfront prewarm progress modal.
pub struct PrewarmModalState {
    handle: Option<PrewarmProgressHandle>,
    show_delay: Duration,
    current_asset_buf: String,
    asset_display_buf: String,
    elapsed_buf: String,
    progress_text_buf: String,
    detail_buf: String,
}

impl Default for PrewarmModalState {
    fn default() -> Self {
        Self::new(None)
    }
}

impl PrewarmModalState {
    pub fn new(handle: Option<PrewarmProgressHandle>) -> Self {
        Self {
            handle,
            show_delay: DEFAULT_MODAL_SHOW_DELAY,
            current_asset_buf: String::with_capacity(256),
            asset_display_buf: String::with_capacity(96),
            elapsed_buf: String::with_capacity(32),
            progress_text_buf: String::with_capacity(48),
            detail_buf: String::with_capacity(96),
        }
    }

    /// Overrides the anti-flash delay (used by deterministic headless tests).
    pub fn with_show_delay(mut self, delay: Duration) -> Self {
        self.show_delay = delay;
        self
    }

    pub fn set_handle(&mut self, handle: Option<PrewarmProgressHandle>) {
        self.handle = handle;
        self.current_asset_buf.clear();
        self.asset_display_buf.clear();
    }

    pub fn handle(&self) -> Option<&PrewarmProgressHandle> {
        self.handle.as_ref()
    }

    /// Cooperatively cancels any active prewarm run (for example when the Editor window closes).
    pub fn cancel_if_active(&self) {
        if let Some(handle) = &self.handle {
            let phase = handle.phase();
            if !matches!(phase, PrewarmPhase::Done | PrewarmPhase::Cancelled) {
                handle.cancel();
            }
        }
    }

    /// Returns whether the modal should be visible and blocking viewport input on this frame.
    pub fn should_display(&self) -> bool {
        let Some(handle) = &self.handle else {
            return false;
        };
        if handle.is_paused() {
            return false;
        }
        let phase = handle.phase();
        if matches!(
            phase,
            PrewarmPhase::Idle | PrewarmPhase::Done | PrewarmPhase::Cancelled
        ) {
            return false;
        }
        let total = handle.total.load(Ordering::Acquire);
        let completed = handle.completed.load(Ordering::Acquire);
        if phase != PrewarmPhase::Indexing && (total == 0 || completed >= total) {
            return false;
        }
        let min_delay_ms = self.show_delay.as_millis().min(u64::MAX as u128) as u64;
        handle.elapsed_ms() >= min_delay_ms
    }

    /// Renders the centered "Importing Assets" modal when prewarming is actively running past
    /// `show_delay`. Automatically clears its handle once prewarming finishes or is cancelled.
    ///
    /// Returns `true` if the modal was rendered on this frame.
    pub fn show_modal(&mut self, ctx: &Context, theme: &Theme) -> bool {
        if let Some(handle) = &self.handle
            && matches!(handle.phase(), PrewarmPhase::Done | PrewarmPhase::Cancelled)
        {
            self.handle = None;
            return false;
        }
        if !self.should_display() {
            // Keep polling lightly while a fast prewarm is still within the anti-flash window
            // so the modal appears promptly if work exceeds `show_delay`. Skip repaint timers
            // while prewarm is paused (e.g. during Play Mode).
            if let Some(handle) = &self.handle
                && !handle.is_paused()
            {
                ctx.request_repaint_after(Duration::from_millis(50));
            }
            return false;
        }

        let Some(handle) = self.handle.clone() else {
            return false;
        };

        // Smooth 30 Hz live refresh even when the user isn't moving the mouse.
        ctx.request_repaint_after(Duration::from_millis(33));

        let phase = handle.phase();
        let completed = handle.completed.load(Ordering::Acquire);
        let total = handle.total.load(Ordering::Acquire);
        let skipped_cached = handle.skipped_cached.load(Ordering::Acquire);
        let imported = handle.imported.load(Ordering::Acquire);
        let failed = handle.failed.load(Ordering::Acquire);
        let bytes_cached = handle.bytes_cached.load(Ordering::Acquire);
        let cancelled = handle.is_cancelled();
        let elapsed_ms = handle.elapsed_ms();

        // Non-blocking copy into reusable scratch buffer (zero alloc once warmed).
        if let Ok(guard) = handle.current_asset.try_lock() {
            self.current_asset_buf.clear();
            self.current_asset_buf.push_str(&guard);
        }
        format_left_elided(&self.current_asset_buf, &mut self.asset_display_buf);

        self.elapsed_buf.clear();
        let _ = write!(
            &mut self.elapsed_buf,
            "{:.1}s",
            (elapsed_ms as f64) / 1000.0
        );

        let fraction = if total > 0 {
            ((completed.min(total)) as f32 / (total as f32)).clamp(0.0, 1.0)
        } else {
            0.0
        };
        let pct = (fraction * 100.0).round() as u32;

        self.progress_text_buf.clear();
        if total > 0 {
            let _ = write!(
                &mut self.progress_text_buf,
                "{} / {}  ({pct}%)",
                completed.min(total),
                total
            );
        } else {
            self.progress_text_buf.push_str("Scanning...");
        }

        self.detail_buf.clear();
        let mb = (bytes_cached as f64) / (1024.0 * 1024.0);
        let _ = write!(
            &mut self.detail_buf,
            "{imported} imported  •  {skipped_cached} cached  •  {mb:.1} MB"
        );
        if failed > 0 {
            let _ = write!(&mut self.detail_buf, "  •  {failed} failed");
        }

        let screen = ctx.content_rect();
        // Dimmed modal backdrop absorbing stray clicks behind the dialog.
        egui::Area::new(Id::NULL.with("prewarm_modal_backdrop"))
            .order(Order::Foreground)
            .fixed_pos(screen.min)
            .show(ctx, |ui| {
                let (rect, _) = ui.allocate_exact_size(screen.size(), Sense::click());
                ui.painter().rect_filled(
                    rect,
                    CornerRadius::ZERO,
                    Color32::from_black_alpha(if theme.dark_mode { 140 } else { 75 }),
                );
            });

        let modal_w = (screen.width() - 48.0).clamp(220., 560.);
        let mut cancel_clicked = false;
        if !cancelled && ctx.input(|i| i.key_pressed(Key::Escape)) {
            cancel_clicked = true;
        }

        egui::Area::new(Id::NULL.with("prewarm_modal_dialog"))
            .order(Order::Tooltip)
            .anchor(Align2::CENTER_CENTER, vec2(0.0, 0.0))
            .show(ctx, |ui| {
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .stroke(Stroke::new(1.0, theme.border_strong))
                    .corner_radius(CornerRadius::same(8))
                    .shadow(Shadow {
                        offset: [0, 12],
                        blur: 28,
                        spread: 0,
                        color: Color32::from_black_alpha(if theme.dark_mode { 170 } else { 70 }),
                    })
                    .inner_margin(Margin::same(16))
                    .show(ui, |ui| {
                        ui.set_width(modal_w);

                        ui.horizontal(|ui| {
                            crate::widgets::icon_widget(
                                ui,
                                20.,
                                crate::widgets::IconKind::Download,
                                theme.sem_prefab,
                            );
                            ui.label(
                                crate::theme::heading("Importing Assets")
                                    .size(19.)
                                    .color(theme.text),
                            );
                            ui.with_layout(
                                egui::Layout::right_to_left(egui::Align::Center),
                                |ui| {
                                    ui.label(
                                        RichText::new(self.elapsed_buf.as_str())
                                            .font(FontId::monospace(12.0))
                                            .color(theme.text_2),
                                    );
                                },
                            );
                        });

                        ui.add_space(6.0);

                        // Active phase label + item counter.
                        let phase_label = if cancelled {
                            "Cancelling prewarm..."
                        } else {
                            phase.label()
                        };
                        ui.horizontal(|ui| {
                            ui.label(
                                RichText::new(phase_label)
                                    .font(FontId::proportional(12.5))
                                    .color(theme.text_2),
                            );
                            ui.with_layout(
                                egui::Layout::right_to_left(egui::Align::Center),
                                |ui| {
                                    ui.label(
                                        RichText::new(self.progress_text_buf.as_str())
                                            .font(FontId::monospace(11.5))
                                            .color(theme.text_2),
                                    );
                                },
                            );
                        });

                        ui.add_space(8.0);

                        // Progress bar (determinate when total > 0, sweeping pulse while indexing).
                        paint_progress_bar(ui, theme, total > 0, fraction, elapsed_ms);

                        ui.add_space(8.0);

                        // Live counters + current asset path.
                        ui.label(
                            RichText::new(self.detail_buf.as_str())
                                .font(FontId::proportional(11.5))
                                .color(theme.text_2),
                        );

                        ui.add_space(4.0);
                        let asset_line = if self.asset_display_buf.is_empty() {
                            "Preparing import cache..."
                        } else {
                            self.asset_display_buf.as_str()
                        };
                        ui.label(
                            RichText::new(asset_line)
                                .font(FontId::monospace(12.0))
                                .color(theme.text_3),
                        );

                        ui.add_space(12.0);
                        ui.separator();
                        ui.add_space(8.0);

                        // Footer row: hint + Skip remaining button.
                        ui.horizontal(|ui| {
                            ui.label(
                                RichText::new("Skipped assets load on demand.")
                                    .font(FontId::proportional(12.0))
                                    .color(theme.text_3),
                            );
                            ui.with_layout(
                                egui::Layout::right_to_left(egui::Align::Center),
                                |ui| {
                                    let btn_label = if cancelled {
                                        "Cancelling..."
                                    } else {
                                        "Skip remaining"
                                    };
                                    let button = egui::Button::new(
                                        RichText::new(btn_label)
                                            .font(FontId::proportional(12.0))
                                            .color(if cancelled {
                                                theme.text_3
                                            } else {
                                                theme.text
                                            }),
                                    )
                                    .min_size(vec2(104.0, 26.0));
                                    if ui.add_enabled(!cancelled, button).clicked() {
                                        cancel_clicked = true;
                                    }
                                },
                            );
                        });
                    });
            });

        if cancel_clicked {
            handle.cancel();
        }
        true
    }
}

fn paint_progress_bar(
    ui: &mut Ui,
    theme: &Theme,
    determinate: bool,
    fraction: f32,
    elapsed_ms: u64,
) {
    let width = ui.available_width().max(120.0);
    let (rect, _) = ui.allocate_exact_size(vec2(width, 6.0), Sense::hover());
    let radius = CornerRadius::same(5);
    let painter = ui.painter();

    painter.rect_filled(rect, radius, theme.input);
    painter.rect_stroke(
        rect,
        radius,
        Stroke::new(1.0, theme.border),
        egui::StrokeKind::Inside,
    );

    let fill_color = theme.selected_strong;
    if determinate {
        let fill_w = (rect.width() * fraction).clamp(0.0, rect.width());
        if fill_w > 0.5 {
            let fill_rect = Rect::from_min_size(rect.min, vec2(fill_w, rect.height()));
            painter.rect_filled(fill_rect, radius, fill_color);
        }
    } else {
        // Indeterminate smooth sweep during initial indexing before total is known.
        let t = ((elapsed_ms % 1400) as f32) / 1400.0;
        let seg_w = rect.width() * 0.28;
        let travel = rect.width() + seg_w;
        let left = (rect.min.x - seg_w + travel * t).clamp(rect.min.x, rect.max.x);
        let right = (rect.min.x + travel * t).clamp(rect.min.x, rect.max.x);
        if right > left + 0.5 {
            let fill_rect =
                Rect::from_min_max(egui::pos2(left, rect.min.y), egui::pos2(right, rect.max.y));
            painter.rect_filled(fill_rect, radius, fill_color);
        }
    }
}

fn format_left_elided(src: &str, out: &mut String) {
    out.clear();
    let count = src.chars().count();
    if count <= MAX_ASSET_DISPLAY_CHARS {
        out.push_str(src);
        return;
    }
    let keep = MAX_ASSET_DISPLAY_CHARS.saturating_sub(3);
    let skip = count - keep;
    let byte_idx = src
        .char_indices()
        .nth(skip)
        .map_or(src.len(), |(idx, _)| idx);
    out.push_str("...");
    out.push_str(&src[byte_idx..]);
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::theme::ThemePreset;
    use egui::{Event, FullOutput, PointerButton, Pos2, RawInput};
    use unbound_runtime::prewarm::PrewarmProgress;

    fn run_modal_frame(
        ctx: &Context,
        modal: &mut PrewarmModalState,
        theme: &Theme,
        events: Vec<Event>,
    ) -> (bool, FullOutput) {
        let mut shown = false;
        let mut out = ctx.run_ui(
            RawInput {
                screen_rect: Some(Rect::from_min_size(Pos2::ZERO, vec2(960.0, 640.0))),
                events,
                ..Default::default()
            },
            |ui| {
                let egui_ctx = ui.ctx().clone();
                shown = modal.show_modal(&egui_ctx, theme);
            },
        );
        out.textures_delta.clear();
        (shown, out)
    }

    fn collect_shapes_text(shape: &egui::Shape, out: &mut Vec<String>) {
        match shape {
            egui::Shape::Text(t) => out.push(t.galley.text().to_owned()),
            egui::Shape::Vec(children) => {
                for child in children {
                    collect_shapes_text(child, out);
                }
            }
            _ => {}
        }
    }

    fn all_text(output: &FullOutput) -> Vec<String> {
        let mut texts = Vec::new();
        for clipped in &output.shapes {
            collect_shapes_text(&clipped.shape, &mut texts);
        }
        texts
    }

    fn find_label_in_shape(shape: &egui::Shape, needle: &str) -> Option<Pos2> {
        match shape {
            egui::Shape::Text(t) if t.galley.text() == needle => {
                Some(t.pos + t.galley.size() * 0.5)
            }
            egui::Shape::Vec(children) => children
                .iter()
                .rev()
                .find_map(|c| find_label_in_shape(c, needle)),
            _ => None,
        }
    }

    fn find_label_center(output: &FullOutput, needle: &str) -> Option<Pos2> {
        output
            .shapes
            .iter()
            .rev()
            .find_map(|clipped| find_label_in_shape(&clipped.shape, needle))
    }

    fn click_events(pos: Pos2, pressed: bool) -> Vec<Event> {
        vec![
            Event::PointerMoved(pos),
            Event::PointerButton {
                pos,
                button: PointerButton::Primary,
                pressed,
                modifiers: Default::default(),
            },
        ]
    }

    #[test]
    fn modal_renders_live_phase_progress_and_cancel_button_while_active() {
        let ctx = Context::default();
        let theme = Theme::from_preset(ThemePreset::Noir);
        theme.apply_to_egui(&ctx);

        let handle = PrewarmProgress::new();
        handle
            .phase
            .store(PrewarmPhase::TexturesAndAtlases as u8, Ordering::Release);
        handle.total.store(100, Ordering::Release);
        handle.completed.store(25, Ordering::Release);
        handle.imported.store(10, Ordering::Release);
        handle.skipped_cached.store(15, Ordering::Release);
        handle
            .bytes_cached
            .store(5 * 1024 * 1024, Ordering::Release);
        *handle.current_asset.lock().unwrap() = "Assets/Textures/HeroDiffuse.png".into();

        let mut modal =
            PrewarmModalState::new(Some(handle.clone())).with_show_delay(Duration::ZERO);
        // Frame 1 sizes the centered Area; Frame 2 positions and paints it.
        assert!(run_modal_frame(&ctx, &mut modal, &theme, vec![]).0);
        let (shown, out) = run_modal_frame(&ctx, &mut modal, &theme, vec![]);
        assert!(shown, "modal must render when prewarm is active");

        let texts = all_text(&out);
        assert!(texts.iter().any(|t| t == "Importing Assets"), "{texts:?}");
        assert!(
            texts
                .iter()
                .any(|t| t == PrewarmPhase::TexturesAndAtlases.label()),
            "{texts:?}"
        );
        assert!(texts.iter().any(|t| t.contains("25 / 100")), "{texts:?}");
        assert!(
            texts
                .iter()
                .any(|t| t.contains("Assets/Textures/HeroDiffuse.png")),
            "{texts:?}"
        );
        assert!(texts.iter().any(|t| t == "Skip remaining"), "{texts:?}");
    }

    #[test]
    fn clicking_cancel_button_triggers_cancellation_on_progress_handle() {
        let ctx = Context::default();
        let theme = Theme::from_preset(ThemePreset::Noir);
        theme.apply_to_egui(&ctx);

        let handle = PrewarmProgress::new();
        handle
            .phase
            .store(PrewarmPhase::ModelsAndAudio as u8, Ordering::Release);
        handle.total.store(50, Ordering::Release);
        handle.completed.store(12, Ordering::Release);

        let mut modal =
            PrewarmModalState::new(Some(handle.clone())).with_show_delay(Duration::ZERO);
        assert!(run_modal_frame(&ctx, &mut modal, &theme, vec![]).0);
        let (shown, out) = run_modal_frame(&ctx, &mut modal, &theme, vec![]);
        assert!(shown);
        let cancel_pos =
            find_label_center(&out, "Skip remaining").expect("Skip remaining button should render");

        assert!(!handle.is_cancelled());
        for pressed in [true, false] {
            run_modal_frame(&ctx, &mut modal, &theme, click_events(cancel_pos, pressed));
        }
        assert!(
            handle.is_cancelled(),
            "clicking Skip remaining must set cancellation on PrewarmProgressHandle"
        );
    }

    #[test]
    fn modal_hides_automatically_when_done_cancelled_zero_pending_or_below_delay() {
        let ctx = Context::default();
        let theme = Theme::from_preset(ThemePreset::Noir);
        theme.apply_to_egui(&ctx);

        // 1. Below default 150ms anti-flash delay -> hidden immediately after creation.
        let fresh = PrewarmProgress::new();
        fresh
            .phase
            .store(PrewarmPhase::TexturesAndAtlases as u8, Ordering::Release);
        fresh.total.store(40, Ordering::Release);
        fresh.completed.store(5, Ordering::Release);
        let mut delayed_modal = PrewarmModalState::new(Some(fresh));
        let (shown, _) = run_modal_frame(&ctx, &mut delayed_modal, &theme, vec![]);
        assert!(
            !shown,
            "warm/fast prewarm below 150ms delay must not flash modal"
        );

        // 2. Zero pending items (total == 0 after indexing) -> hidden.
        let empty = PrewarmProgress::new();
        empty
            .phase
            .store(PrewarmPhase::TexturesAndAtlases as u8, Ordering::Release);
        empty.total.store(0, Ordering::Release);
        let mut empty_modal = PrewarmModalState::new(Some(empty)).with_show_delay(Duration::ZERO);
        let (shown, _) = run_modal_frame(&ctx, &mut empty_modal, &theme, vec![]);
        assert!(!shown, "0 total items must not show modal");

        // 3. Zero pending items (completed == total) -> hidden.
        let finished_count = PrewarmProgress::new();
        finished_count
            .phase
            .store(PrewarmPhase::ScenesAndPrefabs as u8, Ordering::Release);
        finished_count.total.store(20, Ordering::Release);
        finished_count.completed.store(20, Ordering::Release);
        let mut count_modal =
            PrewarmModalState::new(Some(finished_count)).with_show_delay(Duration::ZERO);
        let (shown, _) = run_modal_frame(&ctx, &mut count_modal, &theme, vec![]);
        assert!(!shown, "completed == total must hide modal");

        // 4. Transition from active -> Done hides modal and clears handle.
        let live = PrewarmProgress::new();
        live.phase
            .store(PrewarmPhase::TexturesAndAtlases as u8, Ordering::Release);
        live.total.store(10, Ordering::Release);
        live.completed.store(3, Ordering::Release);
        let mut live_modal =
            PrewarmModalState::new(Some(live.clone())).with_show_delay(Duration::ZERO);
        assert!(run_modal_frame(&ctx, &mut live_modal, &theme, vec![]).0);
        live.phase
            .store(PrewarmPhase::Done as u8, Ordering::Release);
        assert!(!run_modal_frame(&ctx, &mut live_modal, &theme, vec![]).0);
        assert!(
            live_modal.handle().is_none(),
            "completed prewarm handle should be released automatically"
        );

        // 5. Transition from active -> Cancelled hides modal and clears handle.
        let cancelled = PrewarmProgress::new();
        cancelled
            .phase
            .store(PrewarmPhase::ModelsAndAudio as u8, Ordering::Release);
        cancelled.total.store(10, Ordering::Release);
        cancelled.completed.store(2, Ordering::Release);
        let mut cancel_modal =
            PrewarmModalState::new(Some(cancelled.clone())).with_show_delay(Duration::ZERO);
        assert!(run_modal_frame(&ctx, &mut cancel_modal, &theme, vec![]).0);
        cancelled
            .phase
            .store(PrewarmPhase::Cancelled as u8, Ordering::Release);
        assert!(!run_modal_frame(&ctx, &mut cancel_modal, &theme, vec![]).0);
        assert!(cancel_modal.handle().is_none());

        // 6. Paused prewarm (e.g. during Play Mode) hides modal without clearing the handle,
        // and resumes displaying when unpaused back in Edit Mode.
        let pausable = PrewarmProgress::new();
        pausable
            .phase
            .store(PrewarmPhase::TexturesAndAtlases as u8, Ordering::Release);
        pausable.total.store(20, Ordering::Release);
        pausable.completed.store(5, Ordering::Release);
        let mut pause_modal =
            PrewarmModalState::new(Some(pausable.clone())).with_show_delay(Duration::ZERO);
        assert!(run_modal_frame(&ctx, &mut pause_modal, &theme, vec![]).0);
        pausable.set_paused(true);
        assert!(!run_modal_frame(&ctx, &mut pause_modal, &theme, vec![]).0);
        assert!(
            pause_modal.handle().is_some(),
            "paused prewarm handle must stay attached so it resumes in Edit Mode"
        );
        pausable.set_paused(false);
        assert!(run_modal_frame(&ctx, &mut pause_modal, &theme, vec![]).0);
    }
}
