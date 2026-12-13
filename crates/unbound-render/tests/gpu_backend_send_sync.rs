#![cfg(feature = "gpu")]

use std::sync::{Arc, OnceLock};
use unbound_render::{backend::GpuBackend, protocol::RenderBackend};

#[test]
fn gpu_backend_in_oncelock_arc_is_send_sync_under_default_recursion_limit() {
    fn assert_render_backend<T: RenderBackend + Send + Sync>() {}
    fn assert_static_holder<T: Sync>() {}

    assert_render_backend::<GpuBackend>();
    assert_static_holder::<OnceLock<Arc<GpuBackend>>>();
}
