//! Native SoA engine world core (`TransformWorld` / `TransformHierarchy`).
//!
//! Each root transform hierarchy owns a pinned `#[repr(C)]` [`TransformHierarchyHeader`] pointing
//! to topologically ordered (parent-before-child) SoA column arrays. Managed `Transform` and
//! `TransformAccess` hold `(header*, slot)` directly for zero-FFI hot reads and fast writes.

pub mod bvh;
pub mod culling;
pub mod draw_table;
pub mod ffi;
pub mod hierarchy;
pub mod light_indexing;
pub mod math;
pub mod particle_mesh;
pub mod particles;
pub mod render_world;
pub mod skinning;
pub mod sprite_batch;
pub mod terrain_trees;
pub mod world;

#[cfg(test)]
mod tests;

pub use hierarchy::{
    HIERARCHY_FLAG_DIRTY, HIERARCHY_FLAG_HAS_RECT, HIERARCHY_FLAG_HAS_RENDER_LINK,
    HIERARCHY_FLAG_MANAGED_FALLBACK, HIERARCHY_FLAG_PARTIAL_READ, HIERARCHY_FLAG_RELEASED,
    NODE_FLAG_ALIVE, NODE_FLAG_HAS_CHANGED, NODE_FLAG_HAS_CHILDREN, NODE_FLAG_IS_RECT,
    NODE_FLAG_WORLD_DIRTY, TransformHierarchyHeader,
};
