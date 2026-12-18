//! OS-backed incremental dirty-path tracker for `RuntimeState::refresh_assets()`.
//!
//! On Linux, `inotify` places filesystem events into a single kernel FIFO queue per watcher
//! instance synchronously before each filesystem syscall returns. Watching a private fence file
//! outside `Assets/` (inside `<unbound_dir>`) on the same watcher lets `drain_dirty()` issue a
//! sub-millisecond FIFO barrier so every edit performed prior to `refresh_assets()` is guaranteed
//! to be drained before returning. Any overflow, watch error, symlink, directory removal, or
//! non-Linux platform seamlessly falls back to the single-pass parallel incremental scan.

use std::collections::HashSet;
use std::path::{Path, PathBuf};

#[cfg(target_os = "linux")]
use std::{
    io::Write as _,
    sync::{
        Arc, Condvar, Mutex,
        atomic::{AtomicU64, Ordering},
    },
    time::Duration,
};

#[cfg(target_os = "linux")]
use notify::{RecursiveMode, Watcher as _};

#[cfg(target_os = "linux")]
static NEXT_FENCE_ID: AtomicU64 = AtomicU64::new(1);

#[cfg(target_os = "linux")]
const FENCE_WAIT_TIMEOUT: Duration = Duration::from_millis(50);

#[cfg(target_os = "linux")]
#[derive(Default)]
struct WatcherState {
    dirty_paths: HashSet<PathBuf>,
    needs_full_scan: bool,
    fence_seen: u64,
}

#[cfg(target_os = "linux")]
struct WatcherShared {
    state: Mutex<WatcherState>,
    fence_cv: Condvar,
}

/// Incremental dirty-path watcher for mutable project asset roots.
pub(crate) struct AssetRefreshWatcher {
    #[cfg(target_os = "linux")]
    roots: Vec<PathBuf>,
    #[cfg(target_os = "linux")]
    shared: Arc<WatcherShared>,
    #[cfg(target_os = "linux")]
    watcher: Mutex<notify::RecommendedWatcher>,
    #[cfg(target_os = "linux")]
    fence_path: PathBuf,
    #[cfg(target_os = "linux")]
    fence_seq: AtomicU64,
}

#[cfg(target_os = "linux")]
impl Drop for AssetRefreshWatcher {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.fence_path);
    }
}

impl AssetRefreshWatcher {
    /// Starts watching `roots` recursively and a private fence file under `fence_dir`.
    /// Returns `None` on non-Linux platforms, when `roots` is empty, or if any root/fence cannot
    /// be watched (callers fall back to the full single-pass parallel scan).
    #[cfg(target_os = "linux")]
    pub(crate) fn new(roots: &[PathBuf], fence_dir: &Path) -> Option<Self> {
        if roots.is_empty() || !roots.iter().all(|r| r.is_dir()) {
            return None;
        }
        std::fs::create_dir_all(fence_dir).ok()?;
        let id = NEXT_FENCE_ID.fetch_add(1, Ordering::Relaxed);
        let fence_path = fence_dir.join(format!("watcher-fence-{}-{id}", std::process::id()));
        std::fs::write(&fence_path, 0u64.to_le_bytes()).ok()?;

        let shared = Arc::new(WatcherShared {
            state: Mutex::new(WatcherState::default()),
            fence_cv: Condvar::new(),
        });
        let cb_shared = Arc::clone(&shared);
        let cb_fence = fence_path.clone();

        let mut watcher =
            match notify::recommended_watcher(move |res: notify::Result<notify::Event>| {
                let mut guard = cb_shared.state.lock().unwrap_or_else(|e| e.into_inner());
                let Ok(event) = res else {
                    guard.needs_full_scan = true;
                    cb_shared.fence_cv.notify_all();
                    return;
                };
                if event.flag() == Some(notify::event::Flag::Rescan) {
                    guard.needs_full_scan = true;
                    cb_shared.fence_cv.notify_all();
                    return;
                }
                if matches!(event.kind, notify::EventKind::Access(_)) {
                    return;
                }
                let mut saw_fence = false;
                for path in event.paths {
                    if path == cb_fence {
                        saw_fence = true;
                        continue;
                    }
                    if matches!(event.kind, notify::EventKind::Other) {
                        guard.needs_full_scan = true;
                    } else {
                        guard.dirty_paths.insert(path);
                    }
                }
                if saw_fence {
                    guard.fence_seen = guard.fence_seen.wrapping_add(1);
                    cb_shared.fence_cv.notify_all();
                }
            }) {
                Ok(w) => w,
                Err(err) => {
                    tracing::debug!("asset refresh watcher unavailable: {err}");
                    let _ = std::fs::remove_file(&fence_path);
                    return None;
                }
            };

        if let Err(err) = watcher.watch(&fence_path, RecursiveMode::NonRecursive) {
            tracing::debug!("asset refresh watcher cannot watch fence: {err}");
            let _ = std::fs::remove_file(&fence_path);
            return None;
        }
        for root in roots {
            if let Err(err) = watcher.watch(root, RecursiveMode::Recursive) {
                tracing::debug!(
                    "asset refresh watcher cannot watch {}: {err}",
                    root.display()
                );
                let _ = std::fs::remove_file(&fence_path);
                return None;
            }
        }

        Some(Self {
            roots: roots.to_vec(),
            shared,
            watcher: Mutex::new(watcher),
            fence_path,
            fence_seq: AtomicU64::new(1),
        })
    }

    #[cfg(not(target_os = "linux"))]
    pub(crate) fn new(_roots: &[PathBuf], _fence_dir: &Path) -> Option<Self> {
        None
    }

    /// Flushes all pending kernel events up to a synchronous fence barrier and returns the dirty
    /// filesystem paths since the last drain. Returns `None` if a full fallback scan is required.
    #[cfg(target_os = "linux")]
    pub(crate) fn drain_dirty(&self) -> Option<HashSet<PathBuf>> {
        let prev_seen = {
            let mut guard = self.shared.state.lock().unwrap_or_else(|e| e.into_inner());
            if guard.needs_full_scan {
                guard.dirty_paths.clear();
                return None;
            }
            guard.fence_seen
        };

        // Trigger the FIFO fence event on the exact watched inode without unlinking or renaming.
        let seq = self.fence_seq.fetch_add(1, Ordering::Relaxed);
        let mut file = std::fs::OpenOptions::new()
            .write(true)
            .truncate(true)
            .open(&self.fence_path)
            .ok()?;
        file.write_all(&seq.to_le_bytes()).ok()?;
        drop(file);

        let guard = self.shared.state.lock().unwrap_or_else(|e| e.into_inner());
        let (mut guard, _) = self
            .shared
            .fence_cv
            .wait_timeout_while(guard, FENCE_WAIT_TIMEOUT, |s| {
                s.fence_seen == prev_seen && !s.needs_full_scan
            })
            .unwrap_or_else(|e| e.into_inner());

        if guard.needs_full_scan || guard.fence_seen == prev_seen {
            guard.dirty_paths.clear();
            guard.needs_full_scan = true;
            return None;
        }
        Some(std::mem::take(&mut guard.dirty_paths))
    }

    #[cfg(not(target_os = "linux"))]
    pub(crate) fn drain_dirty(&self) -> Option<HashSet<PathBuf>> {
        None
    }

    /// Explicitly watches a newly discovered subdirectory tree to close the `mkdir -p` race where
    /// nested children are created before `notify` attaches a watch to the new parent directory.
    #[cfg(target_os = "linux")]
    pub(crate) fn watch_subtree(&self, dir: &Path) -> bool {
        let mut watcher = self.watcher.lock().unwrap_or_else(|e| e.into_inner());
        watcher.watch(dir, RecursiveMode::Recursive).is_ok()
    }

    #[cfg(not(target_os = "linux"))]
    pub(crate) fn watch_subtree(&self, _dir: &Path) -> bool {
        false
    }

    /// Forces the next `drain_dirty()` to return `None` (triggering a full fallback scan).
    #[cfg(target_os = "linux")]
    pub(crate) fn mark_needs_full_scan(&self) {
        let mut guard = self.shared.state.lock().unwrap_or_else(|e| e.into_inner());
        guard.needs_full_scan = true;
        guard.dirty_paths.clear();
    }

    #[cfg(not(target_os = "linux"))]
    pub(crate) fn mark_needs_full_scan(&self) {}

    /// Re-attaches recursive watches on all roots and clears `needs_full_scan` immediately before
    /// a full scan runs, so any concurrent edit arriving during the scan is recorded into
    /// `dirty_paths` rather than discarded.
    #[cfg(target_os = "linux")]
    pub(crate) fn resync_before_full_scan(&self) -> bool {
        let mut watcher = self.watcher.lock().unwrap_or_else(|e| e.into_inner());
        for root in &self.roots {
            if !root.is_dir() {
                return false;
            }
            let _ = watcher.unwatch(root);
            if watcher.watch(root, RecursiveMode::Recursive).is_err() {
                return false;
            }
        }
        drop(watcher);
        let mut guard = self.shared.state.lock().unwrap_or_else(|e| e.into_inner());
        guard.dirty_paths.clear();
        guard.needs_full_scan = false;
        true
    }

    #[cfg(not(target_os = "linux"))]
    pub(crate) fn resync_before_full_scan(&self) -> bool {
        false
    }
}
