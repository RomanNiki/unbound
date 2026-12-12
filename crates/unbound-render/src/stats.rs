//! Per-frame native renderer statistics collected in Rust (`UnityRenderer`) with zero allocation.

/// Per-frame native renderer statistics collected in Rust (`UnityRenderer`) with zero allocation.
#[derive(Clone, Copy, Debug, Default)]
pub struct RenderStats {
    pub draw_calls: u32,
    pub batches: u32,
    pub set_pass_calls: u32,
    pub triangles: u64,
    pub vertices: u64,
    pub render_passes: u32,
    pub shadow_passes: u32,
    pub shadow_caster_draws: u32,
    pub render_thread_ms: f32,
    pub main_thread_ms: f32,
}
