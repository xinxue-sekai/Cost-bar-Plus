//! Frame store with an in-memory buffer and an optional disk spill mode.
//!
//! The [`FrameStore`] is the central buffer that holds captured frames until
//! all in-order consumers have finished processing them. The production
//! capture pipeline uses [`FrameStore::memory_only`], which never creates
//! directories, never writes frames to disk and never spills; capture is
//! bounded by backpressure instead. The disk-spill path (and its eager
//! spill-directory creation) is kept unchanged for callers that explicitly
//! construct a store with [`FrameStore::new`].
//!
//! Concurrency model
//! -----------------
//! The store is internally synchronized via a single `Mutex`. Contention is
//! low because the only writers are the capture thread (one `push` per frame)
//! and the per-consumer sender threads (one `reload_spilled` per slow
//! consumer). All other operations are reads under the lock.

use std::collections::{BTreeMap, HashSet};
use std::path::PathBuf;
use std::sync::Mutex;

use super::frame::{Frame, FrameId, SpilledFrame};

/// Configuration for the frame store's disk-spill behaviour.
#[derive(Clone, Debug)]
pub struct SpillConfig {
    /// Directory to write spilled frame files into. Created on first spill.
    pub spill_dir: PathBuf,
    /// Maximum total in-memory bytes before spilling begins. Defaults to
    /// 512 MiB if the caller does not override.
    pub max_in_memory_bytes: usize,
}

impl SpillConfig {
    pub const DEFAULT_MAX_BYTES: usize = 512 * 1024 * 1024;

    pub fn new(spill_dir: PathBuf) -> Self {
        Self {
            spill_dir,
            max_in_memory_bytes: Self::DEFAULT_MAX_BYTES,
        }
    }
}

/// Internal record for a frame currently held by the store. A frame is in
/// exactly one of three states: in-memory, spilled-to-disk, or being reloaded.
#[derive(Clone)]
enum FrameSlot {
    /// Frame is fully in memory and ready to hand out.
    InMemory(Frame),
    /// Frame's pixel buffer has been written to disk; metadata is preserved
    /// so the buffer can be reloaded if a consumer asks for it.
    Spilled(SpilledFrame),
}

impl FrameSlot {
    #[allow(dead_code)]
    fn id(&self) -> FrameId {
        match self {
            FrameSlot::InMemory(f) => f.id,
            FrameSlot::Spilled(s) => s.id,
        }
    }

    #[allow(dead_code)]
    fn approx_heap_bytes(&self) -> usize {
        match self {
            FrameSlot::InMemory(f) => f.approx_heap_bytes(),
            FrameSlot::Spilled(_) => 64, // just the path + metadata
        }
    }
}

pub struct FrameStoreInner {
    slots: BTreeMap<FrameId, FrameSlot>,
    total_in_memory_bytes: usize,
    spill_config: SpillConfig,
    spill_counter: u64,
    spilling: HashSet<FrameId>,
    /// When false the store is memory-only: no spill files are ever written
    /// and the spill directory is never created.
    disk_spill_enabled: bool,
}

#[derive(Clone, Debug)]
pub enum StoreError {
    SpillIo(String),
    ReloadIo(String),
    NotFound(FrameId),
}

impl std::fmt::Display for StoreError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            StoreError::SpillIo(msg) => write!(f, "frame spill I/O error: {msg}"),
            StoreError::ReloadIo(msg) => write!(f, "frame reload I/O error: {msg}"),
            StoreError::NotFound(id) => write!(f, "frame {id} not found in store"),
        }
    }
}

impl std::error::Error for StoreError {}

pub struct FrameStore {
    inner: Mutex<FrameStoreInner>,
}

impl FrameStore {
    /// Create a store that may spill older frames to disk when over budget.
    pub fn new(spill_config: SpillConfig) -> std::io::Result<Self> {
        std::fs::create_dir_all(&spill_config.spill_dir)?;
        Ok(Self {
            inner: Mutex::new(FrameStoreInner {
                slots: BTreeMap::new(),
                total_in_memory_bytes: 0,
                spill_config,
                spill_counter: 0,
                spilling: HashSet::new(),
                disk_spill_enabled: true,
            }),
        })
    }

    /// Create a memory-only store. It never touches the filesystem: no spill
    /// directory is created and [`Self::maybe_spill`] is a no-op returning 0.
    /// The production capture pipeline uses this mode so frames only ever
    /// live in memory and growth is bounded by backpressure, not by disk.
    pub fn memory_only(spill_config: SpillConfig) -> Self {
        Self {
            inner: Mutex::new(FrameStoreInner {
                slots: BTreeMap::new(),
                total_in_memory_bytes: 0,
                spill_config,
                spill_counter: 0,
                spilling: HashSet::new(),
                disk_spill_enabled: false,
            }),
        }
    }

    /// Add a freshly captured frame to the store. Returns the frame's assigned
    /// id (which is just `frame.id` — the caller is responsible for assigning
    /// monotonic ids).
    pub fn push(&self, frame: Frame) -> FrameId {
        let id = frame.id;
        let heap = frame.approx_heap_bytes();
        let mut inner = self.inner.lock().expect("frame store poisoned");
        inner.total_in_memory_bytes = inner.total_in_memory_bytes.saturating_add(heap);
        inner.slots.insert(id, FrameSlot::InMemory(frame));
        // Spill check happens lazily on `release_before` / `get` to avoid
        // blocking the capture thread on disk I/O. Callers that care about
        // tight memory bounds should call `maybe_spill` periodically.
        id
    }

    /// Fetch a frame by id. If the frame has been spilled to disk, it is
    /// reloaded into memory (and stays in memory until the next spill cycle).
    pub fn get(&self, id: FrameId) -> Result<Frame, StoreError> {
        loop {
            let (frame, needs_reload) = {
                let inner = self.inner.lock().expect("frame store poisoned");
                match inner.slots.get(&id) {
                    Some(FrameSlot::InMemory(frame)) => (Some(frame.clone()), false),
                    Some(FrameSlot::Spilled(_)) => (None, true),
                    None => return Err(StoreError::NotFound(id)),
                }
            };
            if let Some(frame) = frame {
                // A concurrent spill may finish after we cloned the in-memory
                // slot but before this return. That is safe: the owned Arc keeps
                // the pixels alive for this consumer.
                return Ok(frame);
            }
            debug_assert!(needs_reload);
            self.reload_spilled(id)?;
        }
    }

    /// Release all frames with id <= `acked`. Called after the cursor registry
    /// has computed the new minimum acked id.
    pub fn release_before(&self, acked: FrameId) {
        let mut inner = self.inner.lock().expect("frame store poisoned");
        release_upto(&mut inner, acked);
    }

    /// Release all frames with id <= `acked` except the newest retained frame,
    /// which is always kept so `SkipToLatest` consumers and late-arriving
    /// readers can always fetch it. Returns the number of frames removed.
    pub fn release_before_keep_latest(&self, acked: FrameId) -> usize {
        let mut inner = self.inner.lock().expect("frame store poisoned");
        let Some(latest) = inner.slots.keys().next_back().copied() else {
            return 0;
        };
        if latest == 0 {
            // The only retained frame is the newest one.
            return 0;
        }
        let limit = acked.min(latest - 1);
        release_upto(&mut inner, limit)
    }

    /// If the in-memory footprint exceeds the configured threshold, spill the
    /// oldest in-memory frames to disk until under threshold. Returns the
    /// number of frames spilled. Always returns `Ok(0)` for a memory-only
    /// store created with [`Self::memory_only`].
    pub fn maybe_spill(&self) -> Result<usize, StoreError> {
        let to_spill: Vec<FrameId> = {
            let inner = self.inner.lock().expect("frame store poisoned");
            if !inner.disk_spill_enabled {
                return Ok(0);
            }
            if inner.total_in_memory_bytes <= inner.spill_config.max_in_memory_bytes {
                return Ok(0);
            }
            inner
                .slots
                .iter()
                .filter_map(|(id, slot)| match slot {
                    FrameSlot::InMemory(_) => Some(*id),
                    FrameSlot::Spilled(_) => None,
                })
                .take(64) // spill at most 64 frames per call to bound latency
                .collect()
        };

        let mut spilled = 0;
        for id in to_spill {
            // Re-check we still need to spill.
            let still_over = {
                let inner = self.inner.lock().expect("frame store poisoned");
                inner.total_in_memory_bytes > inner.spill_config.max_in_memory_bytes
            };
            if !still_over {
                break;
            }
            self.spill_one(id)?;
            spilled += 1;
        }
        Ok(spilled)
    }

    fn spill_one(&self, id: FrameId) -> Result<(), StoreError> {
        self.spill_one_with(id, |path, data| std::fs::write(path, data))
    }

    fn spill_one_with<F>(&self, id: FrameId, write: F) -> Result<(), StoreError>
    where
        F: FnOnce(&std::path::Path, &[u8]) -> std::io::Result<()>,
    {
        let (frame, spilled) = {
            let mut inner = self.inner.lock().expect("frame store poisoned");
            if !inner.disk_spill_enabled || !inner.spilling.insert(id) {
                return Ok(());
            }
            let frame = match inner.slots.get(&id) {
                Some(FrameSlot::InMemory(frame)) => frame.clone(),
                Some(FrameSlot::Spilled(_)) | None => {
                    inner.spilling.remove(&id);
                    return Ok(());
                }
            };
            inner.spill_counter += 1;
            let spill_path = inner
                .spill_config
                .spill_dir
                .join(format!("frame_{id:020}.bin"));
            let spilled = SpilledFrame {
                id: frame.id,
                width: frame.width,
                height: frame.height,
                format: frame.format,
                capture_duration_us: frame.capture_duration_us,
                capture_timestamp_ns: frame.capture_timestamp_ns,
                spill_path,
            };
            (frame, spilled)
        };

        self.write_spill_with(id, &frame, &spilled, write)
    }

    fn write_spill_with<F>(
        &self,
        id: FrameId,
        frame: &Frame,
        spilled: &SpilledFrame,
        write: F,
    ) -> Result<(), StoreError>
    where
        F: FnOnce(&std::path::Path, &[u8]) -> std::io::Result<()>,
    {
        // Keep the in-memory slot visible while I/O is in progress. Consumers
        // can continue to clone the frame, and release_before can safely drop
        // it. The slot changes to Spilled only after the write succeeds.
        match write(&spilled.spill_path, frame.data.as_slice()) {
            Ok(()) => {
                let mut inner = self.inner.lock().expect("frame store poisoned");
                inner.spilling.remove(&id);
                match inner.slots.get(&id) {
                    Some(FrameSlot::InMemory(current)) if current.id == frame.id => {
                        inner.total_in_memory_bytes = inner
                            .total_in_memory_bytes
                            .saturating_sub(current.approx_heap_bytes());
                        inner.slots.insert(id, FrameSlot::Spilled(spilled.clone()));
                    }
                    Some(FrameSlot::Spilled(_)) | Some(FrameSlot::InMemory(_)) | None => {
                        // The frame was released or replaced while writing.
                        let _ = std::fs::remove_file(&spilled.spill_path);
                    }
                }
                Ok(())
            }
            Err(error) => {
                let mut inner = self.inner.lock().expect("frame store poisoned");
                inner.spilling.remove(&id);
                Err(StoreError::SpillIo(error.to_string()))
            }
        }
    }

    fn reload_spilled(&self, id: FrameId) -> Result<(), StoreError> {
        let spilled = {
            let inner = self.inner.lock().expect("frame store poisoned");
            match inner.slots.get(&id) {
                Some(FrameSlot::Spilled(s)) => s.clone(),
                _ => return Ok(()),
            }
        };

        let spill_path = spilled.spill_path.clone();
        let frame = spilled
            .reload()
            .map_err(|e| StoreError::ReloadIo(e.to_string()))?;
        let heap = frame.approx_heap_bytes();

        let mut inner = self.inner.lock().expect("frame store poisoned");
        match inner.slots.get(&id) {
            Some(FrameSlot::Spilled(current)) if current.spill_path == spill_path => {
                inner.total_in_memory_bytes = inner.total_in_memory_bytes.saturating_add(heap);
                inner.slots.insert(id, FrameSlot::InMemory(frame));
            }
            // Another consumer already reloaded it, or release_before removed it.
            Some(FrameSlot::InMemory(_)) | Some(FrameSlot::Spilled(_)) | None => {}
        }
        Ok(())
    }

    /// Current in-memory footprint in bytes. For diagnostics.
    pub fn in_memory_bytes(&self) -> usize {
        self.inner
            .lock()
            .expect("frame store poisoned")
            .total_in_memory_bytes
    }

    /// Total number of frames currently held (in-memory + spilled).
    pub fn len(&self) -> usize {
        self.inner.lock().expect("frame store poisoned").slots.len()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// The smallest frame id currently retained (in-memory or spilled), or
    /// `None` if the store is empty. Frames form a contiguous range (release
    /// removes a prefix), so this is the oldest frame a consumer can still be
    /// served.
    pub fn oldest_id(&self) -> Option<FrameId> {
        self.inner
            .lock()
            .expect("frame store poisoned")
            .slots
            .keys()
            .next()
            .copied()
    }

    /// The largest frame id currently retained, or `None` if the store is
    /// empty.
    pub fn latest_id(&self) -> Option<FrameId> {
        self.inner
            .lock()
            .expect("frame store poisoned")
            .slots
            .keys()
            .next_back()
            .copied()
    }

    /// Clone the newest retained frame if its id is >= `min_id`. The newest
    /// frame is cloned while holding the store lock, so a concurrent release
    /// cannot make the returned id vanish between picking it and reading it.
    /// Returns `Ok(None)` when the store holds no frame with id >= `min_id`.
    pub fn latest_ge(&self, min_id: FrameId) -> Result<Option<Frame>, StoreError> {
        loop {
            let spilled_id = {
                let inner = self.inner.lock().expect("frame store poisoned");
                match inner.slots.iter().next_back() {
                    None => return Ok(None),
                    Some((id, _)) if *id < min_id => return Ok(None),
                    Some((_, FrameSlot::InMemory(frame))) => return Ok(Some(frame.clone())),
                    Some((id, FrameSlot::Spilled(_))) => *id,
                }
            };
            self.reload_spilled(spilled_id)?;
        }
    }
}

/// Remove all slots with id <= `limit`, updating byte accounting and deleting
/// any spill files. Caller holds the store lock.
fn release_upto(inner: &mut FrameStoreInner, limit: FrameId) -> usize {
    let to_remove: Vec<FrameId> = inner.slots.range(..=limit).map(|(id, _)| *id).collect();
    let mut removed = 0;
    for id in to_remove {
        if let Some(slot) = inner.slots.remove(&id) {
            removed += 1;
            match slot {
                FrameSlot::InMemory(f) => {
                    inner.total_in_memory_bytes = inner
                        .total_in_memory_bytes
                        .saturating_sub(f.approx_heap_bytes());
                }
                FrameSlot::Spilled(sp) => {
                    // Best-effort delete of the spill file; ignore errors.
                    let _ = std::fs::remove_file(&sp.spill_path);
                }
            }
        }
    }
    removed
}

#[cfg(test)]
mod tests {
    use super::{FrameSlot, FrameStore, SpillConfig};
    use crate::analysis::scanner::PixelFormat;
    use crate::pipeline::frame::Frame;
    use std::{
        sync::{Arc, Barrier},
        thread,
        time::{SystemTime, UNIX_EPOCH},
    };

    fn temp_dir() -> std::path::PathBuf {
        let stamp = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        std::env::temp_dir().join(format!("ruler_frame_store_{stamp}"))
    }

    fn frame(id: u64) -> Frame {
        Frame {
            id,
            width: 2,
            height: 2,
            format: PixelFormat::Rgba,
            capture_duration_us: 10,
            capture_timestamp_ns: 20,
            data: Arc::new(vec![id as u8; 16]),
        }
    }

    #[test]
    fn consumer_can_read_frame_while_spill_write_is_in_flight() {
        let spill_dir = temp_dir();
        let store = Arc::new(
            FrameStore::new(SpillConfig {
                spill_dir: spill_dir.clone(),
                max_in_memory_bytes: 0,
            })
            .unwrap(),
        );
        store.push(frame(7));

        let writing = Arc::new(Barrier::new(2));
        let finish_write = Arc::new(Barrier::new(2));
        let writer_store = Arc::clone(&store);
        let writer_writing = Arc::clone(&writing);
        let writer_finish = Arc::clone(&finish_write);
        let writer = thread::spawn(move || {
            writer_store.spill_one_with(7, |path, bytes| {
                writer_writing.wait();
                writer_finish.wait();
                std::fs::write(path, bytes)
            })
        });

        writing.wait();
        let during_spill = store.get(7).expect("frame remains readable in memory");
        assert_eq!(during_spill.data.as_slice(), &[7; 16]);
        finish_write.wait();
        writer.join().unwrap().unwrap();

        let spilled = store.get(7).expect("completed spill can reload");
        assert_eq!(spilled.data.as_slice(), &[7; 16]);
        assert!(matches!(
            store.inner.lock().unwrap().slots.get(&7),
            Some(FrameSlot::InMemory(_))
        ));

        drop(store);
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[test]
    fn release_while_spilling_discards_the_completed_spill_file() {
        let spill_dir = temp_dir();
        let store = Arc::new(
            FrameStore::new(SpillConfig {
                spill_dir: spill_dir.clone(),
                max_in_memory_bytes: 0,
            })
            .unwrap(),
        );
        store.push(frame(9));

        let writing = Arc::new(Barrier::new(2));
        let finish_write = Arc::new(Barrier::new(2));
        let writer_store = Arc::clone(&store);
        let writer_writing = Arc::clone(&writing);
        let writer_finish = Arc::clone(&finish_write);
        let writer = thread::spawn(move || {
            writer_store.spill_one_with(9, |path, bytes| {
                writer_writing.wait();
                writer_finish.wait();
                std::fs::write(path, bytes)
            })
        });

        writing.wait();
        store.release_before(9);
        finish_write.wait();
        writer.join().unwrap().unwrap();
        assert!(store.get(9).is_err());
        assert!(!spill_dir.join("frame_00000000000000000009.bin").exists());

        drop(store);
        let _ = std::fs::remove_dir_all(spill_dir);
    }
}
