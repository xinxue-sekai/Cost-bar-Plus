//! Three-layer architecture — Layer 1: capture pipeline.
//!
//! The [`CapturePipeline`] owns the capture backend, runs a dedicated capture
//! thread, and exposes a Windows named pipe endpoint that any number of
//! consumers can connect to. Each consumer has a forward-only cursor and a
//! policy (`InOrder` or `SkipToLatest`) that controls delivery semantics.
//!
//! Frames are held in an in-memory [`FrameStore`] until the `InOrder` /
//! `InOrderCancellable` consumers have finished processing them. The
//! production pipeline never writes frames to disk: the store runs in
//! memory-only mode and the newest frame is always retained. When pending
//! frames exceed the configured byte budget (default 512 MiB) or the pending
//! frame cap, the capture thread applies interruptible backpressure before
//! enqueueing the next frame instead of dropping frames or spilling.
//!
//! Threading model
//! ---------------
//! - **Capture thread**: captures frames from the backend, assigns monotonic
//!   ids, waits for in-memory capacity (backpressure), pushes them to the
//!   `FrameStore`, updates the "latest frame id" atomic, and notifies
//!   consumer sender threads via a condvar.
//! - **Accept thread**: accepts new named pipe connections, reads the
//!   subscribe packet, registers the consumer in the registry, and spawns a
//!   sender thread (rolling back the registration if the spawn fails).
//! - **Sender thread** (one per consumer): for `InOrder`, pushes frames in
//!   order and waits for acks; for `SkipToLatest`, waits for `RPUL` from the
//!   client and responds with the latest available frame, staying on the same
//!   request until a newer frame arrives or shutdown.
//! - **Janitor thread**: periodically releases frames consumed by `InOrder`
//!   consumers (ignoring `SkipToLatest`), always retaining the newest frame.
//!
//! Public API
//! ----------
//! - [`CapturePipeline::start`] — start the pipeline.
//! - [`CapturePipeline::connect_consumer`] — connect an in-process consumer.
//! - [`CapturePipeline::pipe_name`] — the named pipe path (for external
//!   consumers to connect to).
//! - [`CapturePipeline::shutdown`] — stop the pipeline.

pub mod cursor;
pub mod frame;
#[cfg(windows)]
pub mod pipe;
pub mod store;
mod timing;

use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use crate::capture::{
    CaptureBackend, CaptureConfig, CapturedFrame, WindowInfo, create_backend,
};
use crate::pipeline::cursor::{ConsumerPolicy, Cursor, CursorRegistry};
use crate::pipeline::frame::{Frame, FrameId};
use crate::pipeline::store::{FrameStore, SpillConfig, StoreError};
use crate::pipeline::timing::{CaptureThrottle, capture_interval_from_delay_ms};

/// Upper bound on retained pending frames, independent of the byte budget.
/// Small frames would otherwise allow the count to grow without bound before
/// the byte budget is reached.
const MAX_PENDING_FRAMES: usize = 256;

#[cfg(windows)]
pub use crate::pipeline::pipe::{ConsumerPipe, PipeError, PipeHandle, PipeServer, protocol};

/// Errors that can occur while starting or running the pipeline.
#[derive(Debug)]
pub enum PipelineError {
    Backend(String),
    Store(StoreError),
    #[cfg(windows)]
    Pipe(PipeError),
    Io(std::io::Error),
    /// Pipeline is shutting down or already shut down.
    Shutdown,
}

impl std::fmt::Display for PipelineError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            PipelineError::Backend(msg) => write!(f, "capture backend error: {msg}"),
            PipelineError::Store(err) => write!(f, "frame store error: {err}"),
            #[cfg(windows)]
            PipelineError::Pipe(err) => write!(f, "pipe error: {err}"),
            PipelineError::Io(err) => write!(f, "I/O error: {err}"),
            PipelineError::Shutdown => write!(f, "pipeline shutting down"),
        }
    }
}

impl std::error::Error for PipelineError {}

impl From<StoreError> for PipelineError {
    fn from(value: StoreError) -> Self {
        PipelineError::Store(value)
    }
}

impl From<std::io::Error> for PipelineError {
    fn from(value: std::io::Error) -> Self {
        PipelineError::Io(value)
    }
}

#[cfg(windows)]
impl From<PipeError> for PipelineError {
    fn from(value: PipeError) -> Self {
        PipelineError::Pipe(value)
    }
}

/// Configuration for starting a [`CapturePipeline`].
#[derive(Clone, Debug)]
pub struct PipelineConfig {
    pub capture: CaptureConfig,
    /// Directory to write spilled frame files into. Created on first spill.
    pub spill_dir: PathBuf,
    /// Maximum total in-memory bytes before spilling begins. Defaults to
    /// 512 MiB.
    pub max_in_memory_bytes: usize,
    /// Minimum wall-clock interval between capture attempts. `None` keeps the
    /// pipeline unthrottled for callers that intentionally drive capture as
    /// fast as the backend can produce frames.
    pub capture_interval: Option<Duration>,
    /// Unique session identifier used to derive the named pipe name. Should
    /// be unique per running process to avoid collisions.
    pub session_id: String,
}

impl PipelineConfig {
    pub fn new(capture: CaptureConfig, spill_dir: PathBuf, session_id: String) -> Self {
        Self {
            capture,
            spill_dir,
            max_in_memory_bytes: SpillConfig::DEFAULT_MAX_BYTES,
            capture_interval: None,
            session_id,
        }
    }

    pub fn with_capture_delay_ms(mut self, delay_ms: Option<f64>) -> Self {
        self.capture_interval = Some(capture_interval_from_delay_ms(delay_ms));
        self
    }
}

/// Information returned by [`CapturePipeline::start`] — the dimensions of the
/// capture target and the pipe name for external consumers.
#[derive(Clone, Debug)]
pub struct PipelineInfo {
    pub width: u32,
    pub height: u32,
    pub window_info: Option<WindowInfo>,
    pub pipe_name: String,
}

/// Internal per-consumer state shared between the accept thread, sender
/// thread, and janitor.
#[allow(dead_code)]
struct ConsumerEntry {
    cursor: Arc<Cursor>,
    /// Latest frame id that the capture thread has produced. The sender
    /// thread reads this to decide whether to send a new frame.
    latest_seen: AtomicU64,
}

#[derive(Clone, Copy, Debug)]
struct CaptureMeta {
    dimensions: (u32, u32),
    window_info: Option<WindowInfo>,
}

const IN_ORDER_WAIT_HEARTBEAT: Duration = Duration::from_millis(100);
/// Poll interval while the capture thread is backpressured.
const BACKPRESSURE_WAIT_INTERVAL: Duration = Duration::from_millis(20);

/// Outcome of waiting for a frame that satisfies a consumer cursor.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum FrameWaitResult {
    /// A frame with `id >= needed` has been captured.
    Ready,
    /// The wait interval elapsed without a suitable frame; the caller decides
    /// whether to keep waiting (and whether to send a heartbeat).
    Timeout,
    /// The pipeline is shutting down.
    Shutdown,
}

struct PipelineInner {
    store: FrameStore,
    /// Monotonically increasing frame id counter. The next captured frame
    /// gets this id.
    next_frame_id: AtomicU64,
    /// Highest frame id produced so far (observability / public API). Frame
    /// readiness is derived from the store's newest retained frame instead so
    /// that it cannot race with release.
    latest_frame_id: AtomicU64,
    /// Byte budget for retained pending frames (the configured
    /// `max_in_memory_bytes`). Production never spills; capture waits instead.
    frame_budget_bytes: usize,
    /// Per-consumer state, keyed by an arbitrary consumer id (assigned at
    /// registration time).
    consumers: Mutex<HashMap<u64, Arc<ConsumerEntry>>>,
    /// Condvar signalled whenever a new frame is pushed. Sender threads wait
    /// on this.
    frame_available: Condvar,
    frame_available_lock: Mutex<()>,
    /// Condvar signalled whenever a consumer's cursor advances. The janitor
    /// waits on this (with timeout) to know when to attempt release.
    cursor_advanced: Condvar,
    cursor_advanced_lock: Mutex<()>,
    /// Aggregate cursor registry, refreshed by the janitor. Reserved for
    /// future observability endpoints.
    #[allow(dead_code)]
    cursor_registry: CursorRegistry,
    /// Dynamic capture target metadata, updated when capture succeeds or the
    /// backend reconnects.
    capture_meta: Mutex<CaptureMeta>,
    shutdown: AtomicBool,
    #[cfg(windows)]
    pipe_server: Option<PipeServer>,
}

impl PipelineInner {
    fn notify_frame_available(&self) {
        let _lock = self
            .frame_available_lock
            .lock()
            .expect("frame_available lock poisoned");
        self.frame_available.notify_all();
    }

    /// Wait until a frame that satisfies `needed` is available for sending,
    /// shutdown is requested, or the heartbeat interval expires. Readiness is
    /// derived from the store's newest retained frame (which is never released)
    /// so a frame cannot be reported ready and then disappear before it is
    /// fetched.
    fn wait_for_frame_at_least(&self, needed: FrameId) -> FrameWaitResult {
        let deadline = Instant::now() + IN_ORDER_WAIT_HEARTBEAT;
        loop {
            if self.shutdown.load(Ordering::SeqCst) {
                return FrameWaitResult::Shutdown;
            }
            if self.store.latest_id().is_some_and(|latest| latest >= needed) {
                return FrameWaitResult::Ready;
            }
            let now = Instant::now();
            if now >= deadline {
                return FrameWaitResult::Timeout;
            }
            let lock = self
                .frame_available_lock
                .lock()
                .expect("frame_available lock poisoned");
            if self.store.latest_id().is_some_and(|latest| latest >= needed) {
                return FrameWaitResult::Ready;
            }
            let _ = self
                .frame_available
                .wait_timeout(lock, deadline.saturating_duration_since(now))
                .expect("frame_available wait poisoned");
        }
    }

    /// Block (interruptibly) before enqueueing a frame until the retained
    /// frames fit the byte budget and pending-frame cap. Never spills to disk
    /// and never drops frames.
    ///
    /// One over-budget frame may be buffered when the store is empty, or when
    /// the currently retained newest frame is no longer needed by any in-order
    /// consumer (it can be replaced). When the newest frame is still needed and
    /// adding another frame would exceed the budget, capture waits: two
    /// over-budget frames are never buffered at once. Capture never waits when
    /// no in-order consumer needs history.
    fn wait_for_enqueue_capacity(&self, incoming_bytes: usize) {
        loop {
            if self.shutdown.load(Ordering::Relaxed) {
                return;
            }
            // Reclaim whatever the in-order consumers have acked right now so
            // capacity is accurate even without a janitor tick.
            self.release_consumed_frames();
            let Some(latest) = self.store.latest_id() else {
                // Empty store: always allow the first (possibly oversized) frame.
                return;
            };
            let retained = self.store.len();
            let within_budget = self
                .store
                .in_memory_bytes()
                .saturating_add(incoming_bytes)
                <= self.frame_budget_bytes
                && retained < MAX_PENDING_FRAMES;
            if within_budget {
                return;
            }
            if !self.newest_needed_by_in_order(latest) {
                // No in-order consumer still needs the retained history (or
                // only the newest frame is held and it can be replaced): allow
                // one over-budget frame to make progress.
                return;
            }
            // Sleep on the frame condvar (bounded timeout, no busy spin) until
            // an ack releases space or shutdown is requested.
            let lock = self
                .frame_available_lock
                .lock()
                .expect("frame_available lock poisoned");
            let _ = self
                .frame_available
                .wait_timeout(lock, BACKPRESSURE_WAIT_INTERVAL)
                .expect("frame_available wait poisoned");
        }
    }

    /// True if any in-order consumer still needs a frame at or before
    /// `latest` (i.e. it has not acknowledged up to `latest`).
    fn newest_needed_by_in_order(&self, latest: FrameId) -> bool {
        let consumers = self.consumers.lock().expect("consumers poisoned");
        consumers.values().any(|entry| {
            is_in_order(entry.cursor.policy())
                && entry
                    .cursor
                    .releasable_upto()
                    .is_none_or(|bound| bound < latest)
        })
    }

    /// Release frames that the in-order consumers have finished with, and
    /// return the number released. Computes the release bound under the
    /// consumer registry lock and releases under that same lock, so a consumer
    /// registered concurrently (waking up and needing history) cannot have
    /// frames deleted from under it.
    fn release_consumed_frames(&self) -> usize {
        let consumers = self.consumers.lock().expect("consumers poisoned");
        let mut bound: Option<FrameId> = Some(FrameId::MAX);
        for entry in consumers.values() {
            if !is_in_order(entry.cursor.policy()) {
                continue;
            }
            bound = match (bound, entry.cursor.releasable_upto()) {
                (Some(current), Some(consumer_bound)) => Some(current.min(consumer_bound)),
                _ => None,
            };
        }
        // No in-order consumer: `bound` stays MAX, so everything older than
        // the newest frame is released immediately (the newest is always kept).
        let released = match bound {
            Some(limit) => self.store.release_before_keep_latest(limit),
            None => 0,
        };
        drop(consumers);
        if released > 0 {
            // Backpressured capture may now have capacity.
            self.notify_frame_available();
        }
        released
    }

    fn notify_cursor_advanced(&self) {
        let _lock = self
            .cursor_advanced_lock
            .lock()
            .expect("cursor_advanced lock poisoned");
        self.cursor_advanced.notify_all();
    }

    fn update_capture_meta(&self, dimensions: (u32, u32), window_info: Option<WindowInfo>) {
        let mut meta = self
            .capture_meta
            .lock()
            .expect("capture_meta lock poisoned");
        meta.dimensions = dimensions;
        meta.window_info = window_info;
    }

    fn capture_meta(&self) -> CaptureMeta {
        *self
            .capture_meta
            .lock()
            .expect("capture_meta lock poisoned")
    }
}

/// The Layer 1 capture pipeline. Owns the capture backend and the named pipe
/// server, and runs the capture/accept/janitor threads.
pub struct CapturePipeline {
    inner: Arc<PipelineInner>,
    info: PipelineInfo,
    capture_thread: Option<JoinHandle<()>>,
    accept_thread: Option<JoinHandle<()>>,
    janitor_thread: Option<JoinHandle<()>>,
}

impl CapturePipeline {
    /// Start the pipeline. Connects to the capture backend, creates the
    /// frame store and named pipe server, and spawns the capture/accept/
    /// janitor threads.
    pub fn start(config: PipelineConfig) -> Result<(Self, PipelineInfo), PipelineError> {
        // Connect backend.
        let mut backend = create_backend(config.capture.clone()).map_err(PipelineError::Backend)?;
        backend.connect().map_err(PipelineError::Backend)?;
        let dims = backend.dimensions();
        let window_info = backend.window_info();
        log::info!(
            "capture pipeline connected: dimensions={}x{}, window_info={:?}",
            dims.0,
            dims.1,
            window_info
        );

        // Create frame store. The production pipeline never writes frames to
        // disk: memory-only mode creates no spill directory and refuses to
        // spill even if `maybe_spill` were called.
        let spill_config = SpillConfig {
            spill_dir: config.spill_dir.clone(),
            max_in_memory_bytes: config.max_in_memory_bytes,
        };
        let store = FrameStore::memory_only(spill_config);

        // Create named pipe server (Windows only).
        #[cfg(windows)]
        let pipe_server = PipeServer::new(&config.session_id)?;
        #[cfg(windows)]
        let pipe_name = pipe_server.pipe_name().to_string();
        #[cfg(not(windows))]
        let pipe_name = String::new();

        let inner = Arc::new(PipelineInner {
            store,
            next_frame_id: AtomicU64::new(0),
            latest_frame_id: AtomicU64::new(0),
            frame_budget_bytes: config.max_in_memory_bytes,
            consumers: Mutex::new(HashMap::new()),
            frame_available: Condvar::new(),
            frame_available_lock: Mutex::new(()),
            cursor_advanced: Condvar::new(),
            cursor_advanced_lock: Mutex::new(()),
            cursor_registry: CursorRegistry::new(),
            capture_meta: Mutex::new(CaptureMeta {
                dimensions: dims,
                window_info,
            }),
            shutdown: AtomicBool::new(false),
            #[cfg(windows)]
            pipe_server: Some(pipe_server),
        });

        let info = PipelineInfo {
            width: dims.0,
            height: dims.1,
            window_info,
            pipe_name: pipe_name.clone(),
        };

        let pipeline = CapturePipeline {
            inner: Arc::clone(&inner),
            info: info.clone(),
            capture_thread: None,
            accept_thread: None,
            janitor_thread: None,
        };

        // Spawn capture thread.
        let capture_inner = Arc::clone(&inner);
        let capture_throttle = CaptureThrottle::new(config.capture_interval);
        let capture_handle = thread::Builder::new()
            .name("ruler-pipeline-capture".to_string())
            .spawn(move || {
                run_capture_loop(capture_inner, backend, capture_throttle);
            })
            .map_err(|e| PipelineError::Io(io_err_from("capture thread", e)))?;

        // Spawn accept thread (Windows only).
        #[cfg(windows)]
        let accept_handle = {
            let accept_inner = Arc::clone(&inner);
            Some(
                thread::Builder::new()
                    .name("ruler-pipeline-accept".to_string())
                    .spawn(move || {
                        run_accept_loop(accept_inner);
                    })
                    .map_err(|e| PipelineError::Io(io_err_from("accept thread", e)))?,
            )
        };
        #[cfg(not(windows))]
        let accept_handle: Option<JoinHandle<()>> = None;

        // Spawn janitor thread.
        let janitor_inner = Arc::clone(&inner);
        let janitor_handle = thread::Builder::new()
            .name("ruler-pipeline-janitor".to_string())
            .spawn(move || {
                run_janitor_loop(janitor_inner);
            })
            .map_err(|e| PipelineError::Io(io_err_from("janitor thread", e)))?;

        let mut pipeline = pipeline;
        pipeline.capture_thread = Some(capture_handle);
        pipeline.accept_thread = accept_handle;
        pipeline.janitor_thread = Some(janitor_handle);

        Ok((pipeline, info))
    }

    /// Initial pipeline information captured at [`Self::start`]. For the
    /// latest dimensions/window metadata after a reconnect, use
    /// [`Self::current_info`].
    pub fn info(&self) -> &PipelineInfo {
        &self.info
    }

    /// Current capture target dimensions and window metadata. Updated as the
    /// capture loop observes new frames or reconnects the backend.
    pub fn current_info(&self) -> PipelineInfo {
        let meta = self.inner.capture_meta();
        PipelineInfo {
            width: meta.dimensions.0,
            height: meta.dimensions.1,
            window_info: meta.window_info,
            pipe_name: self.info.pipe_name.clone(),
        }
    }

    pub fn pipe_name(&self) -> &str {
        &self.info.pipe_name
    }

    /// The id of the most recently produced frame. Useful for connecting an
    /// `InOrder` consumer that should start from "now" rather than from the
    /// beginning of the (possibly long-since-released) stream.
    pub fn latest_frame_id(&self) -> FrameId {
        self.inner.latest_frame_id.load(Ordering::Acquire)
    }

    /// Connect an in-process consumer with the given policy.
    ///
    /// For `SkipToLatest` consumers, `start_frame_id` is typically 0 (start
    /// from the next produced frame). For `InOrder` consumers, `start_frame_id`
    /// is the first frame id the consumer wants to receive.
    ///
    /// Only available on Windows — the named pipe transport is Windows-only.
    #[cfg(windows)]
    pub fn connect_consumer(
        &self,
        policy: ConsumerPolicy,
        start_frame_id: FrameId,
    ) -> Result<ConsumerPipe, PipelineError> {
        ConsumerPipe::connect(&self.info.pipe_name, policy, start_frame_id)
            .map_err(PipelineError::Io)
    }

    /// Shut down the pipeline. Signals all threads to stop and joins them.
    pub fn shutdown(&mut self) {
        self.inner.shutdown.store(true, Ordering::SeqCst);
        self.inner.notify_frame_available();
        self.inner.notify_cursor_advanced();
        #[cfg(windows)]
        if let Some(server) = &self.inner.pipe_server {
            server.shutdown();
        }

        if let Some(handle) = self.capture_thread.take() {
            let _ = handle.join();
        }
        if let Some(handle) = self.accept_thread.take() {
            let _ = handle.join();
        }
        if let Some(handle) = self.janitor_thread.take() {
            let _ = handle.join();
        }
    }
}

impl Drop for CapturePipeline {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn io_err_from(ctx: &str, e: std::io::Error) -> std::io::Error {
    std::io::Error::other(format!("failed to spawn {ctx}: {e}"))
}

const CAPTURE_ERROR_LOG_INTERVAL: u32 = 120;
const RECONNECT_ERROR_LOG_INTERVAL: u32 = 10;
const DEFAULT_RECONNECT_BACKOFF: Duration = Duration::from_millis(100);
const MAX_RECONNECT_BACKOFF: Duration = Duration::from_secs(2);

#[derive(Clone, Copy, Debug)]
struct CaptureRecoveryPolicy {
    initial_backoff: Duration,
    max_backoff: Duration,
}

impl CaptureRecoveryPolicy {
    fn next_backoff(&self, current: Duration) -> Duration {
        current.saturating_mul(2).min(self.max_backoff)
    }
}

impl Default for CaptureRecoveryPolicy {
    fn default() -> Self {
        Self {
            initial_backoff: DEFAULT_RECONNECT_BACKOFF,
            max_backoff: MAX_RECONNECT_BACKOFF,
        }
    }
}

/// Capture loop: continuously captures frames from the backend and pushes
/// them to the frame store. On a capture error the dead backend connection is
/// discarded and re-established with bounded exponential backoff.
fn run_capture_loop(
    inner: Arc<PipelineInner>,
    backend: Box<dyn CaptureBackend>,
    throttle: CaptureThrottle,
) {
    run_capture_loop_with_recovery(
        inner,
        backend,
        throttle,
        CaptureRecoveryPolicy::default(),
        sleep_or_shutdown,
    );
}

fn run_capture_loop_with_recovery<F>(
    inner: Arc<PipelineInner>,
    mut backend: Box<dyn CaptureBackend>,
    throttle: CaptureThrottle,
    recovery: CaptureRecoveryPolicy,
    mut sleep_or_shutdown: F,
) where
    F: FnMut(&PipelineInner, Duration) -> bool,
{
    let pipeline_start = Instant::now();
    let mut capture_error_streak = 0u32;
    while !inner.shutdown.load(Ordering::Relaxed) {
        let capture_start = Instant::now();
        let captured: CapturedFrame = match backend.capture_frame() {
            Ok(frame) => {
                if capture_error_streak > 0 {
                    log::info!(
                        "capture pipeline: capture recovered after {capture_error_streak} consecutive error(s)"
                    );
                    capture_error_streak = 0;
                }
                frame
            }
            Err(error) => {
                if inner.shutdown.load(Ordering::Relaxed) {
                    break;
                }
                capture_error_streak = capture_error_streak.saturating_add(1);
                if capture_error_streak == 1
                    || capture_error_streak % CAPTURE_ERROR_LOG_INTERVAL == 0
                {
                    log::error!(
                        "capture pipeline: capture error (streak {capture_error_streak}): {error}; reconnecting"
                    );
                }
                backend.disconnect();
                if !reconnect_backend(&inner, &mut *backend, recovery, &mut sleep_or_shutdown) {
                    break;
                }
                continue;
            }
        };
        let capture_dur_us = capture_start.elapsed().as_micros() as u64;
        let timestamp_ns = pipeline_start.elapsed().as_nanos() as u64;
        inner.update_capture_meta((captured.width, captured.height), backend.window_info());

        let frame_id = inner.next_frame_id.fetch_add(1, Ordering::SeqCst);
        let frame = Frame {
            id: frame_id,
            width: captured.width,
            height: captured.height,
            format: captured.format,
            capture_duration_us: capture_dur_us,
            capture_timestamp_ns: timestamp_ns,
            data: std::sync::Arc::new(captured.data),
        };

        // Backpressure before enqueueing: waits (interruptibly) while retained
        // history needed by in-order consumers exceeds the byte budget or the
        // pending-frame cap. No frames are dropped and nothing is spilled.
        inner.wait_for_enqueue_capacity(frame.approx_heap_bytes());
        if inner.shutdown.load(Ordering::Relaxed) {
            break;
        }
        inner.store.push(frame);
        inner.latest_frame_id.store(frame_id, Ordering::Release);
        inner.notify_frame_available();
        // Reclaim synchronously: with no in-order consumer the store drops to
        // the newest frame immediately, so memory stays bounded even between
        // janitor ticks (or in unthrottled capture).
        inner.release_consumed_frames();
        throttle.sleep_after_capture(capture_start);
    }
    log::info!("capture pipeline: capture loop exiting");
    backend.disconnect();
}

fn reconnect_backend<F>(
    inner: &PipelineInner,
    backend: &mut dyn CaptureBackend,
    recovery: CaptureRecoveryPolicy,
    sleep_or_shutdown: &mut F,
) -> bool
where
    F: FnMut(&PipelineInner, Duration) -> bool,
{
    let mut backoff = recovery.initial_backoff;
    let mut attempt = 0u32;
    loop {
        if inner.shutdown.load(Ordering::SeqCst) {
            return false;
        }
        if sleep_or_shutdown(inner, backoff) {
            return false;
        }
        if inner.shutdown.load(Ordering::SeqCst) {
            return false;
        }

        attempt = attempt.saturating_add(1);
        match backend.connect() {
            Ok(()) => {
                let dims = backend.dimensions();
                let window_info = backend.window_info();
                inner.update_capture_meta(dims, window_info);
                log::info!(
                    "capture pipeline: reconnected to backend after {attempt} attempt(s): dimensions={}x{}, window_info={:?}",
                    dims.0,
                    dims.1,
                    window_info
                );
                return true;
            }
            Err(error) => {
                let next_backoff = recovery.next_backoff(backoff);
                if attempt == 1 || attempt % RECONNECT_ERROR_LOG_INTERVAL == 0 {
                    log::error!(
                        "capture pipeline: reconnect attempt {attempt} failed: {error}; next retry in {:?}",
                        next_backoff
                    );
                }
                backoff = next_backoff;
            }
        }
    }
}

/// Sleep for `duration`, waking early with `true` if the pipeline shuts down.
fn sleep_or_shutdown(inner: &PipelineInner, duration: Duration) -> bool {
    if duration.is_zero() {
        return inner.shutdown.load(Ordering::SeqCst);
    }
    let deadline = Instant::now() + duration;
    loop {
        if inner.shutdown.load(Ordering::SeqCst) {
            return true;
        }
        let now = Instant::now();
        if now >= deadline {
            return inner.shutdown.load(Ordering::SeqCst);
        }
        let wait = (deadline - now).min(Duration::from_millis(50));
        let lock = inner
            .frame_available_lock
            .lock()
            .expect("frame_available lock poisoned");
        let _ = inner
            .frame_available
            .wait_timeout(lock, wait)
            .expect("frame_available wait poisoned");
    }
}

/// Accept loop (Windows only): accepts new named pipe connections and
/// spawns a sender thread per consumer.
#[cfg(windows)]
fn run_accept_loop(inner: Arc<PipelineInner>) {
    let server = match &inner.pipe_server {
        Some(s) => s,
        None => return,
    };
    let mut next_consumer_id: u64 = 0;
    while !inner.shutdown.load(Ordering::Relaxed) {
        let (pipe, policy, start_frame_id) = match server.accept() {
            Ok(triple) => triple,
            Err(PipeError::Shutdown) => break,
            Err(error) => {
                log::error!("capture pipeline: accept error: {error}");
                thread::sleep(Duration::from_millis(50));
                continue;
            }
        };

        let consumer_id = next_consumer_id;
        next_consumer_id += 1;
        let cursor = Arc::new(Cursor::new(policy, start_frame_id));
        let entry = Arc::new(ConsumerEntry {
            cursor: Arc::clone(&cursor),
            latest_seen: AtomicU64::new(start_frame_id),
        });

        inner
            .consumers
            .lock()
            .expect("consumers poisoned")
            .insert(consumer_id, Arc::clone(&entry));

        let sender_inner = Arc::clone(&inner);
        let sender_cursor = Arc::clone(&cursor);
        let cleanup_inner = Arc::clone(&inner);
        let spawn_result = thread::Builder::new()
            .name(format!("ruler-pipeline-sender-{consumer_id}"))
            .spawn(move || {
                run_sender_loop(sender_inner, pipe, policy, sender_cursor);
                // Remove ourselves from the registry on exit, then wake the
                // janitor so retention/backpressure reflects the departure.
                let mut cleanup = cleanup_inner.consumers.lock().expect("consumers poisoned");
                cleanup.remove(&consumer_id);
                drop(cleanup);
                cleanup_inner.notify_cursor_advanced();
            });
        if let Err(error) = spawn_result {
            // Registration failed: roll back the entry (dropping it also drops
            // the pipe) so a dead consumer can never pin retention forever.
            log::error!(
                "capture pipeline: failed to spawn sender for consumer {consumer_id}: {error}"
            );
            inner
                .consumers
                .lock()
                .expect("consumers poisoned")
                .remove(&consumer_id);
            inner.notify_cursor_advanced();
        }
    }
    log::info!("capture pipeline: accept loop exiting");
}

/// Minimal frame transport used by the per-consumer sender loops. The
/// production transport is the Windows named pipe (`PipeHandle`); tests
/// substitute an in-memory channel.
trait FrameChannel {
    fn write_frame(&mut self, frame: &Frame) -> std::io::Result<()>;
    fn write_wait(&mut self) -> std::io::Result<()>;
    fn write_no_frame(&mut self) -> std::io::Result<()>;
    fn write_error(&mut self, message: &str) -> std::io::Result<()>;
    fn read_ack(&mut self) -> std::io::Result<FrameId>;
    fn read_pull(&mut self) -> std::io::Result<()>;
}

#[cfg(windows)]
impl FrameChannel for PipeHandle {
    fn write_frame(&mut self, frame: &Frame) -> std::io::Result<()> {
        pipe::write_frame(self, frame)
    }

    fn write_wait(&mut self) -> std::io::Result<()> {
        pipe::write_wait(self)
    }

    fn write_no_frame(&mut self) -> std::io::Result<()> {
        pipe::write_no_frame(self)
    }

    fn write_error(&mut self, message: &str) -> std::io::Result<()> {
        pipe::write_error(self, message)
    }

    fn read_ack(&mut self) -> std::io::Result<FrameId> {
        pipe::read_ack(self).map_err(|err| std::io::Error::other(err.to_string()))
    }

    fn read_pull(&mut self) -> std::io::Result<()> {
        pipe::read_pull(self).map_err(|err| std::io::Error::other(err.to_string()))
    }
}

/// Sender loop (Windows only): per-consumer thread that delivers frames over
/// the named pipe.
#[cfg(windows)]
fn run_sender_loop(
    inner: Arc<PipelineInner>,
    mut pipe: PipeHandle,
    policy: ConsumerPolicy,
    cursor: Arc<Cursor>,
) {
    match policy {
        ConsumerPolicy::InOrder => run_in_order_sender(&inner, &mut pipe, &cursor, false),
        ConsumerPolicy::InOrderCancellable => run_in_order_sender(&inner, &mut pipe, &cursor, true),
        ConsumerPolicy::SkipToLatest => run_skip_to_latest_sender(&inner, &mut pipe, &cursor),
    }
}

fn run_in_order_sender<C: FrameChannel>(
    inner: &PipelineInner,
    channel: &mut C,
    cursor: &Cursor,
    cancellable: bool,
) {
    while !inner.shutdown.load(Ordering::Relaxed) {
        let next_id = cursor.next_to_deliver();
        // Wait until a frame with id >= next_id exists, or send a heartbeat so
        // consumers with cancellation needs can poll without closing the pipe.
        match inner.wait_for_frame_at_least(next_id) {
            FrameWaitResult::Ready => {}
            FrameWaitResult::Timeout => {
                if cancellable && channel.write_wait().is_err() {
                    break;
                }
                continue;
            }
            FrameWaitResult::Shutdown => break,
        }

        let frame = match inner.store.get(next_id) {
            Ok(frame) => frame,
            Err(StoreError::NotFound(_)) => {
                // `next_id` was released before we could deliver it: the
                // consumer started behind the store's retention window (e.g. a
                // calibration consumer joining a long-running pipeline), or
                // every consumer acked past it during a release cycle. Frames
                // form a contiguous range, so a missing `next_id` is older than
                // the oldest retained frame — skip forward to that frame rather
                // than tearing down the connection with an error.
                if let Some(oldest) = inner.store.oldest_id() {
                    log::debug!(
                        "capture pipeline: in-order frame {next_id} already released; \
                         skipping forward to {oldest}"
                    );
                    cursor.record_ack(oldest.saturating_sub(1));
                    cursor.mark_delivered(oldest);
                }
                continue;
            }
            Err(err) => {
                log::error!("capture pipeline: frame {next_id} unavailable: {err}");
                let _ = channel.write_error(&format!("frame {next_id} unavailable"));
                break;
            }
        };

        if let Err(err) = channel.write_frame(&frame) {
            log::debug!("capture pipeline: in-order sender write failed: {err}");
            break;
        }

        // Wait for ack.
        match channel.read_ack() {
            Ok(acked_id) => {
                cursor.mark_delivered(acked_id.saturating_add(1));
                cursor.record_ack(acked_id);
                inner.notify_cursor_advanced();
            }
            Err(err) => {
                log::debug!("capture pipeline: in-order sender ack failed: {err}");
                break;
            }
        }
    }
    log::debug!("capture pipeline: in-order sender exiting");
}

fn run_skip_to_latest_sender<C: FrameChannel>(
    inner: &PipelineInner,
    channel: &mut C,
    cursor: &Cursor,
) {
    'outer: while !inner.shutdown.load(Ordering::Relaxed) {
        // Wait for the client to ask for a frame.
        if let Err(err) = channel.read_pull() {
            log::debug!("capture pipeline: skip-to-latest sender read_pull failed: {err}");
            break;
        }

        // A single RPUL stays outstanding until it is answered: keep waiting
        // for a frame newer than the consumer's cursor instead of reading the
        // next pull (the client is blocked waiting for this response) and
        // without dropping the request on a wait timeout.
        loop {
            if inner.shutdown.load(Ordering::Relaxed) {
                // RNON is only ever sent on shutdown.
                let _ = channel.write_no_frame();
                break 'outer;
            }
            match inner.wait_for_frame_at_least(cursor.next_to_deliver()) {
                FrameWaitResult::Ready => {
                    let frame = match inner.store.latest_ge(cursor.next_to_deliver()) {
                        Ok(Some(frame)) => frame,
                        Ok(None) => {
                            // Released between the readiness check and the
                            // read; keep waiting for a newer frame.
                            continue;
                        }
                        Err(err) => {
                            log::error!("capture pipeline: latest frame unavailable: {err}");
                            let _ = channel.write_error(&format!("latest frame unavailable: {err}"));
                            break 'outer;
                        }
                    };
                    if let Err(err) = channel.write_frame(&frame) {
                        log::debug!("capture pipeline: skip-to-latest sender write failed: {err}");
                        break 'outer;
                    }
                    // The newest frame is delivered; advance past it.
                    cursor.mark_delivered(frame.id.saturating_add(1));
                    cursor.record_ack(frame.id);
                    inner.notify_cursor_advanced();
                    break;
                }
                FrameWaitResult::Timeout => continue,
                FrameWaitResult::Shutdown => {
                    let _ = channel.write_no_frame();
                    break 'outer;
                }
            }
        }
    }
    log::debug!("capture pipeline: skip-to-latest sender exiting");
}

/// Janitor loop: periodically releases frames consumed by in-order consumers.
/// Never spills to disk — production capture is bounded by backpressure.
fn run_janitor_loop(inner: Arc<PipelineInner>) {
    while !inner.shutdown.load(Ordering::Relaxed) {
        inner.release_consumed_frames();

        // Wait for the next cursor-advance notification or a timeout.
        let lock = inner
            .cursor_advanced_lock
            .lock()
            .expect("cursor_advanced lock poisoned");
        let _ = inner
            .cursor_advanced
            .wait_timeout(lock, Duration::from_millis(500))
            .expect("cursor_advanced wait poisoned");
    }
    log::info!("capture pipeline: janitor loop exiting");
}

fn is_in_order(policy: ConsumerPolicy) -> bool {
    matches!(
        policy,
        ConsumerPolicy::InOrder | ConsumerPolicy::InOrderCancellable
    )
}

#[cfg(test)]
mod tests {
    use super::{
        CaptureBackend, CaptureMeta, CapturePipeline, CaptureRecoveryPolicy, CaptureThrottle,
        ConsumerEntry, Cursor, CursorRegistry, FrameChannel, FrameStore, PipelineInfo,
        PipelineInner, SpillConfig, WindowInfo, run_capture_loop_with_recovery,
        run_in_order_sender, run_skip_to_latest_sender,
    };
    use crate::analysis::scanner::PixelFormat;
    use crate::capture::CapturedFrame;
    use crate::pipeline::cursor::ConsumerPolicy;
    use crate::pipeline::frame::{Frame, FrameId};
    use std::collections::HashMap;
    use std::path::PathBuf;
    use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
    use std::sync::mpsc;
    use std::sync::{Arc, Condvar, Mutex};
    use std::thread;
    use std::time::{Duration, Instant};

    fn test_inner(
        name: &str,
        dimensions: (u32, u32),
        window_info: Option<WindowInfo>,
    ) -> (Arc<PipelineInner>, PathBuf) {
        test_inner_with_budget(name, dimensions, window_info, 16 * 1024 * 1024)
    }

    fn test_inner_with_budget(
        name: &str,
        dimensions: (u32, u32),
        window_info: Option<WindowInfo>,
        frame_budget_bytes: usize,
    ) -> (Arc<PipelineInner>, PathBuf) {
        let spill_dir = std::env::temp_dir().join(format!(
            "ruler-pipeline-test-{}-{name}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let _ = std::fs::remove_dir_all(&spill_dir);
        // Production parity: memory-only store, never creates the spill dir.
        let store = FrameStore::memory_only(SpillConfig {
            spill_dir: spill_dir.clone(),
            max_in_memory_bytes: frame_budget_bytes,
        });
        let inner = Arc::new(PipelineInner {
            store,
            next_frame_id: AtomicU64::new(0),
            latest_frame_id: AtomicU64::new(0),
            frame_budget_bytes,
            consumers: Mutex::new(HashMap::new()),
            frame_available: Condvar::new(),
            frame_available_lock: Mutex::new(()),
            cursor_advanced: Condvar::new(),
            cursor_advanced_lock: Mutex::new(()),
            cursor_registry: CursorRegistry::new(),
            capture_meta: Mutex::new(CaptureMeta {
                dimensions,
                window_info,
            }),
            shutdown: AtomicBool::new(false),
            #[cfg(windows)]
            pipe_server: None,
        });
        (inner, spill_dir)
    }

    /// A frame with `side * side` RGBA pixels: heap footprint is
    /// `side*side*4 + 64` bytes (e.g. side 4 -> 128 bytes).
    fn test_frame(id: FrameId, side: u32) -> Frame {
        let bytes = (side as usize) * (side as usize) * 4;
        Frame {
            id,
            width: side,
            height: side,
            format: PixelFormat::Rgba,
            capture_duration_us: 1,
            capture_timestamp_ns: 2,
            data: Arc::new(vec![id as u8; bytes]),
        }
    }

    fn push_test_frame(inner: &PipelineInner, frame: Frame) {
        let id = frame.id;
        inner.store.push(frame);
        inner.latest_frame_id.store(id, Ordering::Release);
        inner.notify_frame_available();
    }

    /// Mirrors the capture loop: enqueue followed by the synchronous reclaim.
    fn capture_push_frame(inner: &PipelineInner, frame: Frame) {
        push_test_frame(inner, frame);
        inner.release_consumed_frames();
    }

    fn register_consumer(
        inner: &PipelineInner,
        id: u64,
        policy: ConsumerPolicy,
        start: FrameId,
    ) -> Arc<Cursor> {
        let cursor = Arc::new(Cursor::new(policy, start));
        inner.consumers.lock().unwrap().insert(
            id,
            Arc::new(ConsumerEntry {
                cursor: Arc::clone(&cursor),
                latest_seen: AtomicU64::new(start),
            }),
        );
        cursor
    }

    /// Unregister a consumer the same way the sender thread cleanup does.
    fn unregister_consumer(inner: &PipelineInner, id: u64) {
        inner.consumers.lock().unwrap().remove(&id);
    }

    struct MockChannel {
        pull_rx: mpsc::Receiver<()>,
        ack_rx: mpsc::Receiver<FrameId>,
        written_tx: mpsc::Sender<FrameId>,
        written: Arc<Mutex<Vec<FrameId>>>,
        no_frame: Arc<AtomicBool>,
        waits: Arc<AtomicU64>,
        errors: Arc<Mutex<Vec<String>>>,
    }

    impl FrameChannel for MockChannel {
        fn write_frame(&mut self, frame: &Frame) -> std::io::Result<()> {
            self.written.lock().unwrap().push(frame.id);
            let _ = self.written_tx.send(frame.id);
            Ok(())
        }

        fn write_wait(&mut self) -> std::io::Result<()> {
            self.waits.fetch_add(1, Ordering::SeqCst);
            Ok(())
        }

        fn write_no_frame(&mut self) -> std::io::Result<()> {
            self.no_frame.store(true, Ordering::SeqCst);
            Ok(())
        }

        fn write_error(&mut self, message: &str) -> std::io::Result<()> {
            self.errors.lock().unwrap().push(message.to_string());
            Ok(())
        }

        fn read_ack(&mut self) -> std::io::Result<FrameId> {
            self.ack_rx.recv().map_err(|_| {
                std::io::Error::new(std::io::ErrorKind::UnexpectedEof, "ack channel closed")
            })
        }

        fn read_pull(&mut self) -> std::io::Result<()> {
            self.pull_rx.recv().map_err(|_| {
                std::io::Error::new(std::io::ErrorKind::UnexpectedEof, "pull channel closed")
            })
        }
    }

    struct MockChannelEnds {
        channel: MockChannel,
        pull_tx: mpsc::Sender<()>,
        ack_tx: mpsc::Sender<FrameId>,
        written_rx: mpsc::Receiver<FrameId>,
        no_frame: Arc<AtomicBool>,
        waits: Arc<AtomicU64>,
    }

    fn mock_channel() -> MockChannelEnds {
        let (pull_tx, pull_rx) = mpsc::channel();
        let (ack_tx, ack_rx) = mpsc::channel();
        let (written_tx, written_rx) = mpsc::channel();
        let no_frame = Arc::new(AtomicBool::new(false));
        let waits = Arc::new(AtomicU64::new(0));
        MockChannelEnds {
            channel: MockChannel {
                pull_rx,
                ack_rx,
                written_tx,
                written: Arc::new(Mutex::new(Vec::new())),
                no_frame: Arc::clone(&no_frame),
                waits: Arc::clone(&waits),
                errors: Arc::new(Mutex::new(Vec::new())),
            },
            pull_tx,
            ack_tx,
            written_rx,
            no_frame,
            waits,
        }
    }

    #[test]
    fn skip_to_latest_pull_waits_through_timeouts_and_answers_once_a_frame_arrives() {
        let (inner, spill_dir) = test_inner("skip_wait", (4, 4), None);
        let cursor = Arc::new(Cursor::new(ConsumerPolicy::SkipToLatest, 0));
        let mock = mock_channel();
        let written = mock.channel.written.clone();
        let sender_inner = Arc::clone(&inner);
        let sender_cursor = Arc::clone(&cursor);
        let mut channel = mock.channel;
        let sender = thread::spawn(move || {
            run_skip_to_latest_sender(&sender_inner, &mut channel, &sender_cursor);
        });

        // One single pull; no frame exists yet.
        mock.pull_tx.send(()).unwrap();
        // Stay idle for several wait intervals: the pull must not be dropped
        // and the sender must not demand another pull.
        thread::sleep(Duration::from_millis(350));
        assert!(written.lock().unwrap().is_empty());
        assert!(!mock.no_frame.load(Ordering::SeqCst));

        // A frame produced later still answers the outstanding pull.
        push_test_frame(&inner, test_frame(0, 4));
        let delivered = mock
            .written_rx
            .recv_timeout(Duration::from_secs(2))
            .expect("outstanding pull answered by the new frame");
        assert_eq!(delivered, 0);
        assert_eq!(*written.lock().unwrap(), vec![0]);

        // Idle again: no extra frame is pushed to the client without a pull.
        thread::sleep(Duration::from_millis(250));
        assert_eq!(*written.lock().unwrap(), vec![0]);
        assert!(!mock.no_frame.load(Ordering::SeqCst));

        // Client closes the connection: sender exits.
        drop(mock.pull_tx);
        sender.join().unwrap();
        assert!(!mock.no_frame.load(Ordering::SeqCst));
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[test]
    fn skip_to_latest_shutdown_wakes_wait_and_sends_rnon() {
        let (inner, spill_dir) = test_inner("skip_shutdown", (4, 4), None);
        let cursor = Arc::new(Cursor::new(ConsumerPolicy::SkipToLatest, 0));
        let mock = mock_channel();
        let sender_inner = Arc::clone(&inner);
        let sender_cursor = Arc::clone(&cursor);
        let mut channel = mock.channel;
        let sender = thread::spawn(move || {
            run_skip_to_latest_sender(&sender_inner, &mut channel, &sender_cursor);
        });

        mock.pull_tx.send(()).unwrap();
        thread::sleep(Duration::from_millis(250));
        assert!(!mock.no_frame.load(Ordering::SeqCst));
        inner.shutdown.store(true, Ordering::SeqCst);
        inner.notify_frame_available();
        sender.join().unwrap();
        assert!(mock.no_frame.load(Ordering::SeqCst), "RNON only on shutdown");
        assert!(mock.written_rx.try_recv().is_err());
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[test]
    fn stopped_in_order_consumer_backpressures_capture_without_dropping_or_disk() {
        // 300-byte budget; each side-4 frame is 128 heap bytes.
        let (inner, spill_dir) = test_inner_with_budget("stopped", (4, 4), None, 300);
        let cursor = register_consumer(&inner, 1, ConsumerPolicy::InOrder, 0);

        // Capture: the first frame always passes, the second passes while only
        // the newest frame (plus one) is retained.
        inner.wait_for_enqueue_capacity(128);
        capture_push_frame(&inner, test_frame(0, 4));
        inner.wait_for_enqueue_capacity(128);
        capture_push_frame(&inner, test_frame(1, 4));
        assert_eq!(inner.store.len(), 2);

        // Consumer stops pulling/acking: the third frame must block, not drop
        // frames and not write to disk.
        let done = Arc::new(AtomicBool::new(false));
        let waiter_inner = Arc::clone(&inner);
        let waiter_done = Arc::clone(&done);
        let waiter = thread::spawn(move || {
            waiter_inner.wait_for_enqueue_capacity(128);
            waiter_done.store(true, Ordering::SeqCst);
        });
        thread::sleep(Duration::from_millis(200));
        assert!(!done.load(Ordering::SeqCst), "capture must wait under backpressure");
        assert_eq!(inner.store.len(), 2, "no queued frame dropped");
        assert!(!spill_dir.exists(), "no spill directory may be created");
        assert_eq!(inner.store.in_memory_bytes(), 256);

        // Consumer resumes: acks frame 0, janitor releases it, capture unblocks.
        cursor.mark_delivered(1);
        cursor.record_ack(0);
        assert_eq!(inner.release_consumed_frames(), 1);
        waiter.join().unwrap();
        assert!(done.load(Ordering::SeqCst));
        assert_eq!(inner.store.latest_id(), Some(1));
        assert!(inner.store.get(1).is_ok());
        assert!(inner.store.get(0).is_err(), "acked frame released");

        // Fill back up to the blocked state, then verify shutdown unblocks a
        // waiting capture even though the consumer never acks.
        inner.wait_for_enqueue_capacity(128);
        capture_push_frame(&inner, test_frame(2, 4));
        assert_eq!(inner.store.len(), 2);
        let shutdown_done = Arc::new(AtomicBool::new(false));
        let shutdown_inner = Arc::clone(&inner);
        let shutdown_flag = Arc::clone(&shutdown_done);
        let shutdown_waiter = thread::spawn(move || {
            shutdown_inner.wait_for_enqueue_capacity(128);
            shutdown_flag.store(true, Ordering::SeqCst);
        });
        thread::sleep(Duration::from_millis(150));
        assert!(!shutdown_done.load(Ordering::SeqCst));
        inner.shutdown.store(true, Ordering::SeqCst);
        shutdown_waiter.join().unwrap();
        assert!(shutdown_done.load(Ordering::SeqCst));
        assert!(!spill_dir.exists());
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[test]
    fn in_order_sender_delivers_in_sequence_while_lagging_and_never_spills() {
        let (inner, spill_dir) = test_inner_with_budget("lag", (4, 4), None, 300);
        let cursor = register_consumer(&inner, 1, ConsumerPolicy::InOrder, 0);
        let mock = mock_channel();
        let sender_inner = Arc::clone(&inner);
        let sender_cursor = Arc::clone(&cursor);
        let mut channel = mock.channel;
        let sender = thread::spawn(move || {
            run_in_order_sender(&sender_inner, &mut channel, &sender_cursor, false);
        });

        // Producer: capture loop equivalent (capacity wait + push), 6 frames.
        let producer_inner = Arc::clone(&inner);
        let producer = thread::spawn(move || {
            for id in 0..6u64 {
                producer_inner.wait_for_enqueue_capacity(128);
                assert!(!producer_inner.shutdown.load(Ordering::SeqCst));
                capture_push_frame(&producer_inner, test_frame(id, 4));
            }
        });

        // Slow in-order client: ack one frame at a time, then let the janitor run.
        let mut delivered = Vec::new();
        for expected in 0..6u64 {
            let got = mock
                .written_rx
                .recv_timeout(Duration::from_secs(5))
                .expect("in-order frame delivered");
            assert_eq!(got, expected, "no frame silently dropped or reordered");
            delivered.push(got);
            mock.ack_tx.send(expected).unwrap();
            let deadline = Instant::now() + Duration::from_secs(2);
            while cursor.acked() < expected && Instant::now() < deadline {
                thread::sleep(Duration::from_millis(2));
            }
            assert_eq!(cursor.acked(), expected);
            inner.release_consumed_frames();
        }
        assert_eq!(delivered, vec![0, 1, 2, 3, 4, 5]);
        producer.join().unwrap();

        // The newest frame is always retained, older acked frames are gone.
        assert_eq!(inner.store.latest_id(), Some(5));
        assert!(inner.store.get(5).is_ok());
        assert!(inner.store.get(4).is_err());

        inner.shutdown.store(true, Ordering::SeqCst);
        inner.notify_frame_available();
        sender.join().unwrap();
        assert!(!spill_dir.exists(), "production pipeline wrote no spill files");
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[test]
    fn in_order_cancellable_sends_wait_heartbeats_and_yields_frames() {
        let (inner, spill_dir) = test_inner("heartbeat", (4, 4), None);
        let cursor = register_consumer(&inner, 1, ConsumerPolicy::InOrderCancellable, 0);
        let mock = mock_channel();
        let sender_inner = Arc::clone(&inner);
        let sender_cursor = Arc::clone(&cursor);
        let mut channel = mock.channel;
        let sender = thread::spawn(move || {
            run_in_order_sender(&sender_inner, &mut channel, &sender_cursor, true);
        });

        thread::sleep(Duration::from_millis(250));
        assert!(mock.waits.load(Ordering::SeqCst) >= 1, "heartbeat while idle");
        assert!(mock.written_rx.try_recv().is_err());

        push_test_frame(&inner, test_frame(0, 4));
        let got = mock.written_rx.recv_timeout(Duration::from_secs(2)).unwrap();
        assert_eq!(got, 0);
        mock.ack_tx.send(0).unwrap();
        let deadline = Instant::now() + Duration::from_secs(2);
        while cursor.next_to_deliver() < 1 && Instant::now() < deadline {
            thread::sleep(Duration::from_millis(2));
        }
        assert_eq!(cursor.next_to_deliver(), 1);

        inner.shutdown.store(true, Ordering::SeqCst);
        inner.notify_frame_available();
        sender.join().unwrap();
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[test]
    fn skip_to_latest_consumers_do_not_pin_retention_and_newest_always_stays() {
        let (inner, spill_dir) = test_inner("retention", (4, 4), None);
        let skip_cursor = register_consumer(&inner, 1, ConsumerPolicy::SkipToLatest, 0);
        for id in 0..3u64 {
            push_test_frame(&inner, test_frame(id, 4));
        }
        // Only SkipToLatest is registered: release down to the newest frame.
        assert_eq!(inner.release_consumed_frames(), 2);
        assert_eq!(inner.store.latest_id(), Some(2));
        assert_eq!(inner.store.len(), 1);
        assert!(inner.store.get(2).is_ok());
        assert!(inner.store.get(0).is_err());
        assert_eq!(skip_cursor.acked(), 0, "skip cursor does not drive retention");

        // An in-order consumer that acked past everything must still not be
        // able to release the newest frame.
        let in_order = register_consumer(&inner, 2, ConsumerPolicy::InOrder, 0);
        in_order.mark_delivered(10);
        in_order.record_ack(9);
        push_test_frame(&inner, test_frame(3, 4));
        push_test_frame(&inner, test_frame(4, 4));
        // Frames 2 and 3 are <= acked(9) and older than the newest (4).
        assert_eq!(inner.release_consumed_frames(), 2);
        assert_eq!(inner.store.latest_id(), Some(4));
        assert!(inner.store.get(4).is_ok());

        // With no in-order consumer left, capture never blocks on a full store.
        unregister_consumer(&inner, 2);
        let started = Instant::now();
        inner.wait_for_enqueue_capacity(usize::MAX / 2);
        assert!(started.elapsed() < Duration::from_millis(200));
        assert!(!spill_dir.exists());
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[test]
    fn concurrent_pushes_acks_and_latest_reads_keep_latest_available() {
        let (inner, spill_dir) = test_inner_with_budget("concurrent", (4, 4), None, 512);
        let cursor = register_consumer(&inner, 1, ConsumerPolicy::InOrder, 0);
        let total = 40u64;
        let producer_inner = Arc::clone(&inner);
        let producer = thread::spawn(move || {
            for id in 0..total {
                producer_inner.wait_for_enqueue_capacity(128);
                assert!(!producer_inner.shutdown.load(Ordering::SeqCst));
                capture_push_frame(&producer_inner, test_frame(id, 4));
            }
        });

        let reader_inner = Arc::clone(&inner);
        let cursor_ref = Arc::clone(&cursor);
        let reader = thread::spawn(move || {
            let mut next = 0u64;
            while next < total {
                if reader_inner.store.latest_id().is_some_and(|l| l >= next) {
                    let frame = reader_inner.store.get(next).expect("in-order frame retained");
                    assert_eq!(frame.id, next);
                    cursor_ref.mark_delivered(next + 1);
                    cursor_ref.record_ack(next);
                    next += 1;
                    reader_inner.release_consumed_frames();
                } else {
                    thread::sleep(Duration::from_millis(1));
                }
            }
        });

        let observer_inner = Arc::clone(&inner);
        let observer = thread::spawn(move || {
            let mut last_seen = 0u64;
            while last_seen + 1 < total {
                if observer_inner.store.latest_id().is_some() {
                    let frame = observer_inner
                        .store
                        .latest_ge(last_seen)
                        .expect("latest lookup succeeds")
                        .expect("newest frame is always retained");
                    assert!(frame.id >= last_seen);
                    last_seen = frame.id;
                } else {
                    thread::sleep(Duration::from_millis(1));
                }
            }
        });

        producer.join().unwrap();
        reader.join().unwrap();
        observer.join().unwrap();
        assert_eq!(cursor.acked(), total - 1);
        assert_eq!(inner.store.latest_id(), Some(total - 1));
        assert!(inner.store.get(total - 1).is_ok());
        assert!(!spill_dir.exists());
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[cfg(windows)]
    #[test]
    fn skip_to_latest_real_pipe_answers_one_pull_after_wait_timeout() {
        use super::{ConsumerPipe, PipeServer};
        let (inner, spill_dir) = test_inner("real_pipe", (4, 4), None);
        let session = format!(
            "pipeline-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        );
        let server = PipeServer::new(&session).unwrap();
        let pipe_name = server.pipe_name().to_string();
        let accept_inner = Arc::clone(&inner);
        let server_thread = thread::spawn(move || {
            let (pipe, policy, start) = server.accept().expect("accept consumer");
            assert_eq!(policy, ConsumerPolicy::SkipToLatest);
            let cursor = Arc::new(Cursor::new(policy, start));
            super::run_sender_loop(accept_inner, pipe, policy, cursor);
        });

        let mut client = ConsumerPipe::connect(&pipe_name, ConsumerPolicy::SkipToLatest, 0)
            .expect("connect consumer pipe");
        let (tx, rx) = mpsc::channel();
        let client_thread = thread::spawn(move || {
            let result = client.recv_frame();
            let _ = tx.send(result.map(|frame| frame.id).map_err(|e| e.to_string()));
        });

        // Let the single RPUL sit through multiple internal wait timeouts.
        thread::sleep(Duration::from_millis(350));
        push_test_frame(&inner, test_frame(0, 4));
        let received = rx
            .recv_timeout(Duration::from_secs(3))
            .expect("single pull answered after timeout")
            .expect("frame received");
        assert_eq!(received, 0);
        client_thread.join().unwrap();

        inner.shutdown.store(true, Ordering::SeqCst);
        inner.notify_frame_available();
        let _ = server_thread.join();
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    struct RecoveringBackend {
        events: Arc<Mutex<Vec<&'static str>>>,
        inner: Arc<PipelineInner>,
        capture_calls: u32,
        dimensions: (u32, u32),
        window_info: Option<WindowInfo>,
    }

    impl CaptureBackend for RecoveringBackend {
        fn connect(&mut self) -> Result<(), String> {
            self.events.lock().unwrap().push("connect");
            self.dimensions = (640, 360);
            self.window_info = Some(WindowInfo {
                hwnd: 42,
                client_left: 10,
                client_top: 20,
                width: 640,
                height: 360,
            });
            Ok(())
        }

        fn capture_frame(&mut self) -> Result<CapturedFrame, String> {
            self.capture_calls += 1;
            if self.capture_calls == 1 {
                self.events.lock().unwrap().push("capture_error");
                return Err("backend disconnected".to_string());
            }
            self.events.lock().unwrap().push("capture_ok");
            self.inner.shutdown.store(true, Ordering::SeqCst);
            let (width, height) = self.dimensions;
            Ok(CapturedFrame {
                data: vec![0; (width * height * 4) as usize],
                width,
                height,
                format: PixelFormat::Bgra,
            })
        }

        fn disconnect(&mut self) {
            self.events.lock().unwrap().push("disconnect");
        }

        fn dimensions(&self) -> (u32, u32) {
            self.dimensions
        }

        fn window_info(&self) -> Option<WindowInfo> {
            self.window_info
        }
    }

    #[test]
    fn capture_error_disconnects_reconnects_and_updates_current_info() {
        let (inner, spill_dir) = test_inner("recover", (100, 100), None);
        let events = Arc::new(Mutex::new(Vec::new()));
        let backend = RecoveringBackend {
            events: Arc::clone(&events),
            inner: Arc::clone(&inner),
            capture_calls: 0,
            dimensions: (100, 100),
            window_info: None,
        };
        let policy = CaptureRecoveryPolicy::default();
        let mut sleeps = Vec::new();

        run_capture_loop_with_recovery(
            Arc::clone(&inner),
            Box::new(backend),
            CaptureThrottle::new(None),
            policy,
            |inner, delay| {
                sleeps.push(delay);
                inner.shutdown.load(Ordering::SeqCst)
            },
        );

        let recorded = events.lock().unwrap().clone();
        assert_eq!(
            &recorded[..4],
            &["capture_error", "disconnect", "connect", "capture_ok"]
        );
        assert_eq!(recorded.last(), Some(&"disconnect"));
        assert_eq!(sleeps, vec![policy.initial_backoff]);

        let pipeline = CapturePipeline {
            inner: Arc::clone(&inner),
            info: PipelineInfo {
                width: 100,
                height: 100,
                window_info: None,
                pipe_name: "test-pipe".to_string(),
            },
            capture_thread: None,
            accept_thread: None,
            janitor_thread: None,
        };
        let info = pipeline.current_info();
        assert_eq!((info.width, info.height), (640, 360));
        assert_eq!(
            info.window_info,
            Some(WindowInfo {
                hwnd: 42,
                client_left: 10,
                client_top: 20,
                width: 640,
                height: 360,
            })
        );
        assert_eq!(info.pipe_name, "test-pipe");
        assert_eq!((pipeline.info().width, pipeline.info().height), (100, 100));

        drop(pipeline);
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    struct FailingBackend {
        events: Arc<Mutex<Vec<&'static str>>>,
    }

    impl CaptureBackend for FailingBackend {
        fn connect(&mut self) -> Result<(), String> {
            self.events.lock().unwrap().push("connect_fail");
            Err("still down".to_string())
        }

        fn capture_frame(&mut self) -> Result<CapturedFrame, String> {
            self.events.lock().unwrap().push("capture_error");
            Err("down".to_string())
        }

        fn disconnect(&mut self) {
            self.events.lock().unwrap().push("disconnect");
        }

        fn dimensions(&self) -> (u32, u32) {
            (100, 100)
        }
    }

    #[test]
    fn reconnect_backoff_is_bounded_and_interruptible_by_shutdown() {
        let (inner, spill_dir) = test_inner("backoff", (100, 100), None);
        let events = Arc::new(Mutex::new(Vec::new()));
        let backend = FailingBackend {
            events: Arc::clone(&events),
        };
        let policy = CaptureRecoveryPolicy {
            initial_backoff: Duration::from_millis(50),
            max_backoff: Duration::from_millis(120),
        };
        let mut sleeps = Vec::new();

        run_capture_loop_with_recovery(
            Arc::clone(&inner),
            Box::new(backend),
            CaptureThrottle::new(None),
            policy,
            |inner, delay| {
                sleeps.push(delay);
                if sleeps.len() >= 4 {
                    inner.shutdown.store(true, Ordering::SeqCst);
                    true
                } else {
                    false
                }
            },
        );

        assert_eq!(
            sleeps,
            vec![
                Duration::from_millis(50),
                Duration::from_millis(100),
                Duration::from_millis(120),
                Duration::from_millis(120),
            ]
        );
        let recorded = events.lock().unwrap().clone();
        assert_eq!(
            recorded
                .iter()
                .filter(|event| **event == "connect_fail")
                .count(),
            3
        );
        assert_eq!(recorded.first(), Some(&"capture_error"));
        assert_eq!(recorded.get(1), Some(&"disconnect"));
        assert_eq!(recorded.last(), Some(&"disconnect"));

        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[test]
    fn capture_path_trims_to_newest_without_janitor_or_disk() {
        let (inner, spill_dir) = test_inner_with_budget("unthrottled", (4, 4), None, 300);
        // A SkipToLatest consumer does not hold retention.
        register_consumer(&inner, 1, ConsumerPolicy::SkipToLatest, 0);
        for id in 0..2000u64 {
            inner.wait_for_enqueue_capacity(128);
            capture_push_frame(&inner, test_frame(id, 4));
            assert_eq!(inner.store.len(), 1, "only the newest frame stays retained");
        }
        assert_eq!(inner.store.latest_id(), Some(1999));
        assert!(inner.store.in_memory_bytes() <= 128);
        assert!(!spill_dir.exists(), "unthrottled capture wrote nothing to disk");

        // Same with no consumers registered at all.
        let (inner, spill_dir) = test_inner_with_budget("unthrottled_none", (4, 4), None, 300);
        for id in 0..500u64 {
            inner.wait_for_enqueue_capacity(128);
            capture_push_frame(&inner, test_frame(id, 4));
            assert_eq!(inner.store.len(), 1);
        }
        assert_eq!(inner.store.latest_id(), Some(499));
        assert!(!spill_dir.exists());
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[test]
    fn oversized_frame_is_replaced_only_after_previous_frame_is_acked() {
        // Budget 100 bytes; a side-4 frame is 128 heap bytes (already over).
        let (inner, spill_dir) = test_inner_with_budget("oversized", (4, 4), None, 100);
        let cursor = register_consumer(&inner, 1, ConsumerPolicy::InOrder, 0);

        // Empty store: the single oversized frame is allowed.
        inner.wait_for_enqueue_capacity(128);
        capture_push_frame(&inner, test_frame(0, 4));
        assert_eq!(inner.store.len(), 1);
        assert_eq!(inner.store.latest_id(), Some(0));

        // Newest frame still needed and adding would exceed budget: must wait,
        // so two over-budget frames are never buffered at once.
        let done = Arc::new(AtomicBool::new(false));
        let waiter_inner = Arc::clone(&inner);
        let waiter_done = Arc::clone(&done);
        let waiter = thread::spawn(move || {
            waiter_inner.wait_for_enqueue_capacity(128);
            waiter_done.store(true, Ordering::SeqCst);
        });
        thread::sleep(Duration::from_millis(200));
        assert!(!done.load(Ordering::SeqCst));
        assert_eq!(inner.store.len(), 1);

        // Once frame 0 is acked it is replaceable: capture proceeds.
        cursor.mark_delivered(1);
        cursor.record_ack(0);
        waiter.join().unwrap();
        assert!(done.load(Ordering::SeqCst));
        capture_push_frame(&inner, test_frame(1, 4));
        assert_eq!(inner.store.len(), 1, "buffer never holds two oversized frames");
        assert_eq!(inner.store.latest_id(), Some(1));
        assert!(inner.store.get(0).is_err(), "acked frame released on push");

        // Frame 1 is needed and unacked: the next over-budget frame waits again.
        let done2 = Arc::new(AtomicBool::new(false));
        let waiter_inner = Arc::clone(&inner);
        let waiter_done = Arc::clone(&done2);
        let waiter = thread::spawn(move || {
            waiter_inner.wait_for_enqueue_capacity(128);
            waiter_done.store(true, Ordering::SeqCst);
        });
        thread::sleep(Duration::from_millis(150));
        assert!(!done2.load(Ordering::SeqCst));
        inner.shutdown.store(true, Ordering::SeqCst);
        inner.notify_frame_available();
        waiter.join().unwrap();
        assert!(!spill_dir.exists());
        let _ = std::fs::remove_dir_all(spill_dir);
    }

    #[test]
    fn release_keeps_frames_a_new_in_order_consumer_still_needs() {
        let (inner, spill_dir) = test_inner("new_consumer", (4, 4), None);
        for id in 0..4u64 {
            push_test_frame(&inner, test_frame(id, 4));
        }
        assert_eq!(inner.store.len(), 4);

        // A new in-order consumer joins from frame 0 before the next reclaim:
        // no frame it needs may be released.
        let cursor = register_consumer(&inner, 1, ConsumerPolicy::InOrder, 0);
        assert_eq!(inner.release_consumed_frames(), 0);
        assert_eq!(inner.store.len(), 4);
        assert!(inner.store.get(0).is_ok());
        assert_eq!(cursor.releasable_upto(), None);

        // After it consumes and acks frame 0, only frame 0 is released.
        cursor.mark_delivered(1);
        cursor.record_ack(0);
        assert_eq!(inner.release_consumed_frames(), 1);
        assert!(inner.store.get(0).is_err());
        assert_eq!(inner.store.oldest_id(), Some(1));
        assert_eq!(inner.store.latest_id(), Some(3));
        assert!(!spill_dir.exists());
        let _ = std::fs::remove_dir_all(spill_dir);
    }
}
