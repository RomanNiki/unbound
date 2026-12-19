//! OS-backed incremental dirty-path tracker for `RuntimeState::refresh_assets()`.
//!
//! On Linux, `inotify` places filesystem events into a single kernel FIFO queue per watcher
//! instance synchronously before each filesystem syscall returns. Watching a private fence
//! directory outside `Assets/` (inside `<unbound_dir>`) on the same watcher lets `drain_dirty()`
//! atomically rename `fence-<prev>` to `fence-<seq>` and wait until `fence_seen >= seq`, forming
//! a sub-millisecond, race-free FIFO barrier so every edit performed prior to `refresh_assets()`
//! is drained before returning. Any overflow, watch error, symlink, directory removal, or
//! non-Linux platform seamlessly falls back to the single-pass parallel incremental scan.

use std::collections::HashSet;
use std::path::{Path, PathBuf};

#[cfg(target_os = "linux")]
use std::{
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
const FENCE_PREFIX: &str = "fence-";

#[cfg(target_os = "linux")]
#[derive(Default)]
struct WatcherState {
    dirty_paths: HashSet<PathBuf>,
    needs_full_scan: bool,
    /// Highest sequence number observed on a `fence-<seq>` event inside `fence_dir`.
    fence_seen: u64,
}

#[cfg(target_os = "linux")]
struct WatcherShared {
    state: Mutex<WatcherState>,
    fence_cv: Condvar,
}

#[cfg(target_os = "linux")]
fn parse_fence_seq(path: &Path, fence_dir: &Path) -> Option<u64> {
    if path.parent() != Some(fence_dir) {
        return None;
    }
    let name = path.file_name()?.to_str()?;
    name.strip_prefix(FENCE_PREFIX)?.parse::<u64>().ok()
}

/// True only for an actual directory on disk (not a symlink to a directory), since `notify`'s
/// recursive inotify walker does not follow symlinks and would register zero watches on a
/// symlinked root.
#[cfg(target_os = "linux")]
fn is_real_dir(path: &Path) -> bool {
    std::fs::symlink_metadata(path).is_ok_and(|m| !m.file_type().is_symlink() && m.is_dir())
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
    fence_dir: PathBuf,
    /// Serializes `drain_dirty()` fence renames and holds the current sequence number on disk.
    #[cfg(target_os = "linux")]
    fence_seq: Mutex<u64>,
}

#[cfg(target_os = "linux")]
impl Drop for AssetRefreshWatcher {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.fence_dir);
    }
}

impl AssetRefreshWatcher {
    /// Starts watching `roots` recursively and a private fence directory under `fence_parent`.
    /// Returns `None` on non-Linux platforms, when `roots` is empty, or if any root/fence cannot
    /// be watched (callers fall back to the full single-pass parallel scan).
    #[cfg(target_os = "linux")]
    pub(crate) fn new(roots: &[PathBuf], fence_parent: &Path) -> Option<Self> {
        if roots.is_empty() || !roots.iter().all(|r| is_real_dir(r)) {
            return None;
        }
        let id = NEXT_FENCE_ID.fetch_add(1, Ordering::Relaxed);
        let fence_dir = fence_parent.join(format!("watcher-fence-{}-{id}", std::process::id()));
        std::fs::create_dir_all(&fence_dir).ok()?;
        let initial_fence = fence_dir.join(format!("{FENCE_PREFIX}0"));
        if std::fs::write(&initial_fence, b"").is_err() {
            let _ = std::fs::remove_dir_all(&fence_dir);
            return None;
        }

        let shared = Arc::new(WatcherShared {
            state: Mutex::new(WatcherState::default()),
            fence_cv: Condvar::new(),
        });
        let cb_shared = Arc::clone(&shared);
        let cb_fence_dir = fence_dir.clone();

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
                // Ignore read-only access events, but keep `Close(Write)` (`IN_CLOSE_WRITE`) so
                // `mmap`-based or flush-on-close writers are never missed.
                if matches!(
                    event.kind,
                    notify::EventKind::Access(kind)
                        if !matches!(
                            kind,
                            notify::event::AccessKind::Close(notify::event::AccessMode::Write)
                        )
                ) {
                    return;
                }
                let mut advanced_fence = false;
                for path in event.paths {
                    if path == cb_fence_dir || path.starts_with(&cb_fence_dir) {
                        if let Some(seq) = parse_fence_seq(&path, &cb_fence_dir)
                            && seq > guard.fence_seen
                        {
                            guard.fence_seen = seq;
                            advanced_fence = true;
                        }
                        continue;
                    }
                    if matches!(
                        event.kind,
                        notify::EventKind::Other
                            | notify::EventKind::Remove(notify::event::RemoveKind::Folder)
                    ) {
                        guard.needs_full_scan = true;
                    } else {
                        guard.dirty_paths.insert(path);
                    }
                }
                if advanced_fence {
                    cb_shared.fence_cv.notify_all();
                }
            }) {
                Ok(w) => w,
                Err(err) => {
                    tracing::debug!("asset refresh watcher unavailable: {err}");
                    let _ = std::fs::remove_dir_all(&fence_dir);
                    return None;
                }
            };

        if let Err(err) = watcher.watch(&fence_dir, RecursiveMode::NonRecursive) {
            tracing::debug!("asset refresh watcher cannot watch fence dir: {err}");
            let _ = std::fs::remove_dir_all(&fence_dir);
            return None;
        }
        for root in roots {
            if let Err(err) = watcher.watch(root, RecursiveMode::Recursive) {
                tracing::debug!(
                    "asset refresh watcher cannot watch {}: {err}",
                    root.display()
                );
                let _ = std::fs::remove_dir_all(&fence_dir);
                return None;
            }
        }

        Some(Self {
            roots: roots.to_vec(),
            shared,
            watcher: Mutex::new(watcher),
            fence_dir,
            fence_seq: Mutex::new(0),
        })
    }

    #[cfg(not(target_os = "linux"))]
    pub(crate) fn new(_roots: &[PathBuf], _fence_parent: &Path) -> Option<Self> {
        None
    }

    /// Flushes all pending kernel events up to a sequence-tagged atomic rename barrier and returns
    /// the dirty filesystem paths since the last drain. Returns `None` if a full fallback scan is
    /// required.
    #[cfg(target_os = "linux")]
    pub(crate) fn drain_dirty(&self) -> Option<HashSet<PathBuf>> {
        let mut seq_guard = self.fence_seq.lock().unwrap_or_else(|e| e.into_inner());
        {
            let mut guard = self.shared.state.lock().unwrap_or_else(|e| e.into_inner());
            if guard.needs_full_scan {
                guard.dirty_paths.clear();
                return None;
            }
        }

        let prev_seq = *seq_guard;
        let next_seq = prev_seq.checked_add(1)?;
        let prev_path = self.fence_dir.join(format!("{FENCE_PREFIX}{prev_seq}"));
        let next_path = self.fence_dir.join(format!("{FENCE_PREFIX}{next_seq}"));
        if std::fs::rename(&prev_path, &next_path).is_err() {
            // Recreate if the fence directory was disturbed externally; fall back to full scan.
            let _ = std::fs::create_dir_all(&self.fence_dir);
            let _ = std::fs::write(&next_path, b"");
            *seq_guard = next_seq;
            self.mark_needs_full_scan();
            return None;
        }
        *seq_guard = next_seq;

        let guard = self.shared.state.lock().unwrap_or_else(|e| e.into_inner());
        let (mut guard, _) = self
            .shared
            .fence_cv
            .wait_timeout_while(guard, FENCE_WAIT_TIMEOUT, |s| {
                s.fence_seen < next_seq && !s.needs_full_scan
            })
            .unwrap_or_else(|e| e.into_inner());

        if guard.needs_full_scan || guard.fence_seen < next_seq {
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
        if !is_real_dir(dir) {
            return false;
        }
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

    /// Re-attaches recursive watches on all roots and the fence directory, then clears
    /// `needs_full_scan` immediately before a full scan runs, so any concurrent edit arriving
    /// during the scan is recorded into `dirty_paths` rather than discarded. Serializes with
    /// `drain_dirty()` via `fence_seq` and marks `needs_full_scan = true` before unwatching so
    /// any failure during re-watching keeps the watcher safely in full-scan fallback mode.
    #[cfg(target_os = "linux")]
    pub(crate) fn resync_before_full_scan(&self) -> bool {
        let seq_guard = self.fence_seq.lock().unwrap_or_else(|e| e.into_inner());
        {
            let mut guard = self.shared.state.lock().unwrap_or_else(|e| e.into_inner());
            guard.needs_full_scan = true;
            guard.dirty_paths.clear();
        }
        if !is_real_dir(&self.fence_dir) {
            let _ = std::fs::remove_file(&self.fence_dir);
            if std::fs::create_dir_all(&self.fence_dir).is_err() {
                return false;
            }
        }
        let current_fence = self.fence_dir.join(format!("{FENCE_PREFIX}{}", *seq_guard));
        if !current_fence.exists() && std::fs::write(&current_fence, b"").is_err() {
            return false;
        }
        let mut watcher = self.watcher.lock().unwrap_or_else(|e| e.into_inner());
        let _ = watcher.unwatch(&self.fence_dir);
        if watcher
            .watch(&self.fence_dir, RecursiveMode::NonRecursive)
            .is_err()
        {
            return false;
        }
        for root in &self.roots {
            if !is_real_dir(root) {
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
        drop(guard);
        drop(seq_guard);
        true
    }

    #[cfg(not(target_os = "linux"))]
    pub(crate) fn resync_before_full_scan(&self) -> bool {
        false
    }
}
