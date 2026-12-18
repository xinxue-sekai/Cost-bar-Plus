//! Three-layer architecture — Layer 1: capture pipeline.
//!
//! The [`CapturePipeline`] owns the capture backend, runs a dedicated capture
//! thread, and exposes a Windows named pipe endpoint that any number of
//! consumers can connect to. Each consumer has a forward-only cursor and a
//! policy (`InOrder` or `SkipToLatest`) that controls delivery semantics.
//!
//! Frames are held in an in-memory [`FrameStore`] until all consumers have
//! finished processing them. When the in-memory footprint exceeds the
//! configured threshold (default 512 MiB), the oldest still-needed frames are
//! spilled to disk and reloaded on demand.
//!
//! Threading model
//! ---------------
//! - **Capture thread**: captures frames from the backend, assigns monotonic
//!   ids, pushes them to the `FrameStore`, updates the "latest frame id"
//!   atomic, and notifies consumer sender threads via a condvar.
//! - **Accept thread**: accepts new named pipe connections, reads the
//!   subscribe packet, registers the consumer in the registry, and spawns a
//!   sender thread.
//! - **Sender thread** (one per consumer): for `InOrder`, pushes frames in
//!   order and waits for acks; for `SkipToLatest`, waits for `RPUL` from the
//!   client and responds with the latest available frame.
//! - **Janitor thread**: periodically recomputes the minimum acked cursor
//!   across all consumers, releases consumed frames from the `FrameStore`,
//!   and triggers disk spill if over threshold.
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

use crate::capture::{CaptureBackend, CaptureConfig, CapturedFrame, WindowInfo, create_backend};
use crate::pipeline::cursor::{ConsumerPolicy, Cursor, CursorRegistry};
use crate::pipeline::frame::{Frame, FrameId};
use crate::pipeline::store::{FrameStore, SpillConfig, StoreError};
use crate::pipeline::timing::{CaptureThrottle, capture_interval_from_delay_ms};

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

struct PipelineInner {
    store: FrameStore,
    /// Monotonically increasing frame id counter. The next captured frame
    /// gets this id.
    next_frame_id: AtomicU64,
    /// Highest frame id produced so far. Read by SkipToLatest senders.
    latest_frame_id: AtomicU64,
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

    fn wait_for_new_frame(&self, after_id: FrameId) -> bool {
        // Wait until a newer frame exists, shutdown is requested, or the
        // heartbeat interval expires so InOrder consumers can observe idle
        // capture and check cancellation.
        let deadline = Instant::now() + IN_ORDER_WAIT_HEARTBEAT;
        loop {
            if self.shutdown.load(Ordering::SeqCst) {
                return false;
            }
            if self.latest_frame_id.load(Ordering::Acquire) > after_id {
                return true;
            }
            let now = Instant::now();
            if now >= deadline {
                return false;
            }
            let lock = self
                .frame_available_lock
                .lock()
                .expect("frame_available lock poisoned");
            if self.latest_frame_id.load(Ordering::Acquire) > after_id {
                return true;
            }
            let _ = self
                .frame_available
                .wait_timeout(lock, deadline.saturating_duration_since(now))
                .expect("frame_available wait poisoned");
        }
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

        // Create frame store.
        let spill_config = SpillConfig {
            spill_dir: config.spill_dir.clone(),
            max_in_memory_bytes: config.max_in_memory_bytes,
        };
        let store = FrameStore::new(spill_config)?;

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

        inner.store.push(frame);
        inner.latest_frame_id.store(frame_id, Ordering::Release);
        inner.notify_frame_available();
        inner.notify_cursor_advanced(); // a new frame may allow release of older ones... no, release happens when cursors advance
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
        let _ = thread::Builder::new()
            .name(format!("ruler-pipeline-sender-{consumer_id}"))
            .spawn(move || {
                run_sender_loop(sender_inner, pipe, policy, sender_cursor);
                // Remove ourselves from the registry on exit.
                cleanup_inner
                    .consumers
                    .lock()
                    .expect("consumers poisoned")
                    .remove(&consumer_id);
                cleanup_inner.notify_cursor_advanced();
            });
    }
    log::info!("capture pipeline: accept loop exiting");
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

#[cfg(windows)]
fn run_in_order_sender(
    inner: &PipelineInner,
    pipe: &mut PipeHandle,
    cursor: &Cursor,
    cancellable: bool,
) {
    while !inner.shutdown.load(Ordering::Relaxed) {
        let next_id = cursor.next_to_deliver();
        // Wait until a frame with id >= next_id exists, or send a heartbeat so
        // consumers with cancellation needs can poll without closing the pipe.
        if !inner.wait_for_new_frame(next_id.saturating_sub(1)) {
            if inner.shutdown.load(Ordering::Relaxed) {
                break;
            }
            if cancellable && pipe::write_wait(pipe).is_err() {
                break;
            }
            continue;
        }
        let latest = inner.latest_frame_id.load(Ordering::Acquire);
        if next_id > latest {
            continue;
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
                let _ = pipe::write_error(pipe, &format!("frame {next_id} unavailable"));
                break;
            }
        };

        if let Err(err) = pipe::write_frame(pipe, &frame) {
            log::debug!("capture pipeline: in-order sender write failed: {err}");
            break;
        }

        // Wait for ack.
        match pipe::read_ack(pipe) {
            Ok(acked_id) => {
                cursor.mark_delivered(acked_id + 1);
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

#[cfg(windows)]
fn run_skip_to_latest_sender(inner: &PipelineInner, pipe: &mut PipeHandle, cursor: &Cursor) {
    while !inner.shutdown.load(Ordering::Relaxed) {
        // Wait for the client to ask for a frame.
        match pipe::read_pull(pipe) {
            Ok(()) => {}
            Err(pipe::PipeError::Shutdown) | Err(pipe::PipeError::Io(_)) => break,
            Err(err) => {
                log::debug!("capture pipeline: skip-to-latest sender read_pull failed: {err}");
                break;
            }
        }

        let last_delivered = cursor.next_to_deliver().saturating_sub(1);
        // Wait until a frame newer than last_delivered exists.
        let _ = inner.wait_for_new_frame(last_delivered);
        if inner.shutdown.load(Ordering::Relaxed) {
            let _ = pipe::write_no_frame(pipe);
            break;
        }

        let latest = inner.latest_frame_id.load(Ordering::Acquire);
        if latest <= last_delivered {
            // Spurious wakeup; loop and wait for next RPUL.
            continue;
        }

        let frame = match inner.store.get(latest) {
            Ok(frame) => frame,
            Err(err) => {
                log::error!("capture pipeline: latest frame {latest} unavailable: {err}");
                let _ = pipe::write_error(pipe, &format!("frame {latest} unavailable"));
                break;
            }
        };

        if let Err(err) = pipe::write_frame(pipe, &frame) {
            log::debug!("capture pipeline: skip-to-latest sender write failed: {err}");
            break;
        }

        // SkipToLatest auto-advances both delivered and acked to the latest.
        cursor.mark_delivered(latest + 1);
        cursor.record_ack(latest);
        inner.notify_cursor_advanced();
    }
    log::debug!("capture pipeline: skip-to-latest sender exiting");
}

/// Janitor loop: periodically releases consumed frames and triggers disk
/// spill if over the memory threshold.
fn run_janitor_loop(inner: Arc<PipelineInner>) {
    while !inner.shutdown.load(Ordering::Relaxed) {
        // Recompute min acked across all consumers.
        let acked_ids: Vec<FrameId> = inner
            .consumers
            .lock()
            .expect("consumers poisoned")
            .values()
            .map(|entry| entry.cursor.acked())
            .collect();

        if let Some(min_acked) = acked_ids.iter().copied().min() {
            inner.store.release_before(min_acked);
        } else {
            // No consumers — release everything older than the latest.
            let latest = inner.latest_frame_id.load(Ordering::Acquire);
            if latest > 0 {
                inner.store.release_before(latest - 1);
            }
        }

        // Spill if over threshold.
        match inner.store.maybe_spill() {
            Ok(count) if count > 0 => {
                log::debug!("capture pipeline: spilled {count} frames to disk");
            }
            Ok(_) => {}
            Err(err) => {
                log::warn!("capture pipeline: spill error: {err}");
            }
        }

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

#[cfg(test)]
mod tests {
    use super::{
        CaptureBackend, CaptureMeta, CapturePipeline, CaptureRecoveryPolicy, CaptureThrottle,
        CursorRegistry, FrameStore, PipelineInfo, PipelineInner, SpillConfig, WindowInfo,
        run_capture_loop_with_recovery,
    };
    use crate::analysis::scanner::PixelFormat;
    use crate::capture::CapturedFrame;
    use std::collections::HashMap;
    use std::path::PathBuf;
    use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
    use std::sync::{Arc, Condvar, Mutex};
    use std::time::Duration;

    fn test_inner(
        name: &str,
        dimensions: (u32, u32),
        window_info: Option<WindowInfo>,
    ) -> (Arc<PipelineInner>, PathBuf) {
        let spill_dir =
            std::env::temp_dir().join(format!("ruler-pipeline-test-{}-{name}", std::process::id()));
        let _ = std::fs::remove_dir_all(&spill_dir);
        let store = FrameStore::new(SpillConfig {
            spill_dir: spill_dir.clone(),
            max_in_memory_bytes: 16 * 1024 * 1024,
        })
        .expect("create test frame store");
        let inner = Arc::new(PipelineInner {
            store,
            next_frame_id: AtomicU64::new(0),
            latest_frame_id: AtomicU64::new(0),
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
}
