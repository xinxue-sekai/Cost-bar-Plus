//! Calibration collector — a temporary Layer 1 InOrder consumer that
//! collects raw pixel-width samples for calibration inference.
//!
//! When the user initiates calibration, the worker connects a new InOrder
//! consumer to the pipeline and runs [`collect_calibration_samples`] on it.
//! The function blocks until two full cost-bar cycles have been collected
//! (or the user cancels). During this time, the L2 analyzer consumer
//! continues to run but its results are ignored — the UI shows the
//! calibration progress instead.

use ruler_core::{
    analysis::{
        calibration::infer_calibration_from_samples_with_ui_scaler_and_total_bar_width, scanner,
    },
    pipeline::{ConsumerPipe, pipe::FrameWait},
};
use std::time::Duration;

use crate::worker::SharedAppState;

const CALIBRATION_CYCLES: usize = 2;
const CALIBRATION_FRAME_WAIT: Duration = Duration::from_millis(100);

fn wait_for_calibration_frame<T>(
    mut receive: impl FnMut(Duration) -> Result<Option<T>, String>,
    mut is_cancelled: impl FnMut() -> bool,
) -> Result<T, String> {
    loop {
        if is_cancelled() {
            return Err(CALIBRATION_CANCELLED.to_string());
        }
        if let Some(frame) = receive(CALIBRATION_FRAME_WAIT)? {
            return Ok(frame);
        }
    }
}

fn recv_calibration_frame(
    pipe: &mut ConsumerPipe,
    is_cancelled: impl FnMut() -> bool,
) -> Result<ruler_core::pipeline::frame::Frame, String> {
    wait_for_calibration_frame(
        |timeout| {
            pipe.recv_frame_timeout(timeout)
                .map(|result| match result {
                    FrameWait::Frame(frame) => Some(frame),
                    FrameWait::Timeout => None,
                })
                .map_err(|error| format!("calibration: recv: {error}"))
        },
        is_cancelled,
    )
}

/// Sentinel error string used to distinguish a user-initiated cancellation
/// from a real failure inside [`collect_calibration_samples`].
pub const CALIBRATION_CANCELLED: &str = "calibration_cancelled";

/// Connect to the pipeline as an InOrder consumer and collect calibration
/// samples. Blocks until `CALIBRATION_CYCLES` full cycles have been collected
/// or the user cancels (via `state.take_cancel_calibration()`).
///
/// `pipe` must be a freshly-connected InOrder consumer. The function
/// consumes it (it is dropped when the function returns).
///
/// Returns the collected cycle samples plus screen dimensions and total bar
/// width — the inputs needed for
/// [`infer_calibration_from_samples_with_ui_scaler_and_total_bar_width`].
pub fn collect_calibration_samples(
    mut pipe: ConsumerPipe,
    state: &SharedAppState,
    roi: ruler_core::analysis::roi::Roi,
    ui_scaler: f64,
) -> Result<(Vec<Vec<i32>>, u32, u32, i32), String> {
    let total_bar_width = roi.1 - roi.0;
    if total_bar_width <= 0 {
        return Err("capture ROI has invalid width".to_string());
    }

    let first_frame = recv_calibration_frame(&mut pipe, || state.take_cancel_calibration())?;
    let screen_width = first_frame.width;
    let screen_height = first_frame.height;

    log::info!(
        "calibration: start collecting — roi=(x1={}, x2={}, y_mid={}) total_bar_width={} \
         frame={}x{} format={:?} ui_scaler={:.3}",
        roi.0,
        roi.1,
        roi.2,
        total_bar_width,
        screen_width,
        screen_height,
        first_frame.format,
        ui_scaler,
    );

    let mut cycle_samples: Vec<Vec<i32>> = Vec::new();
    let mut current_cycle_data: Vec<i32> = Vec::new();
    let mut previous_cost_state_raw: Option<i32> = None;
    let mut is_collecting_cycle = false;
    let mut progress = CalibrationProgress::new(total_bar_width);
    let mut frames_seen: u64 = 0;
    let mut some_count: u64 = 0;
    let mut none_streak: u64 = 0;
    let mut last_progress: f32 = 0.0;

    let mut frame = first_frame;

    while cycle_samples.len() < CALIBRATION_CYCLES {
        // Poll the cancel flag every frame so a right-click "cancel" aborts
        // the loop promptly instead of waiting for both cycles to complete.
        if state.take_cancel_calibration() {
            return Err(CALIBRATION_CANCELLED.to_string());
        }

        let current_cost_state_raw = scanner::get_raw_filled_pixel_width(
            &frame.data,
            frame.width,
            frame.height,
            frame.format,
            roi,
        );

        frames_seen += 1;

        if let Some(current) = current_cost_state_raw {
            some_count += 1;
            none_streak = 0;

            if let Some(previous) = previous_cost_state_raw {
                if (previous as f64) > total_bar_width as f64 * 0.9
                    && (current as f64) < total_bar_width as f64 * 0.1
                {
                    is_collecting_cycle = true;
                    if !current_cycle_data.is_empty() {
                        let n = current_cycle_data.len();
                        cycle_samples.push(std::mem::take(&mut current_cycle_data));
                        log::info!(
                            "calibration: captured cycle {}/{} ({} samples)",
                            cycle_samples.len(),
                            CALIBRATION_CYCLES,
                            n,
                        );
                    } else {
                        log::info!(
                            "calibration: detected full->empty wrap (prev={previous}, cur={current}); \
                             began collecting cycle data"
                        );
                    }
                }
            }

            if is_collecting_cycle && cycle_samples.len() < CALIBRATION_CYCLES {
                current_cycle_data.push(current);
            }

            let progress_percent =
                progress.update(current, cycle_samples.len(), is_collecting_cycle);
            last_progress = progress_percent;
            state.update_ui(|ui, _| {
                ui.mode = crate::ui_state::OverlayMode::Calibrating;
                ui.progress_percent = progress_percent;
                ui.cursor_blocked = false;
                ui.message.clear();
            });
            previous_cost_state_raw = Some(current);
        } else {
            none_streak += 1;
            previous_cost_state_raw = None;
        }

        // Diagnostic logging (throttled). The collection loop is otherwise
        // silent, so these lines are the only window into *why* progress may be
        // stuck: a bar that reads `None`/empty every frame points at a wrong
        // ROI, a resolution/format mismatch, or simply not being in battle.
        if frames_seen <= 5 || frames_seen % 30 == 0 {
            match current_cost_state_raw {
                Some(c) => log::debug!(
                    "calibration: frame#{frames_seen} width={c}/{total_bar_width} \
                     collecting={is_collecting_cycle} cycles={}/{} progress={last_progress:.1}% \
                     (some={some_count})",
                    cycle_samples.len(),
                    CALIBRATION_CYCLES,
                ),
                None => log::debug!(
                    "calibration: frame#{frames_seen} width=None (bar not detected) \
                     none_streak={none_streak} (some={some_count})"
                ),
            }
        }
        if none_streak == 60 || (none_streak > 60 && none_streak % 120 == 0) {
            log::warn!(
                "calibration: cost bar not detected for {none_streak} consecutive frames — \
                 check that you are in battle and that ROI/resolution match (roi x1={}, x2={})",
                roi.0,
                roi.1,
            );
        }

        // Ack the frame we just processed.
        if let Err(err) = pipe.ack(frame.id) {
            return Err(format!("calibration: ack failed: {err}"));
        }

        if cycle_samples.len() < CALIBRATION_CYCLES {
            frame = recv_calibration_frame(&mut pipe, || state.take_cancel_calibration())?;
        }
    }

    state.update_ui(|ui, _| {
        ui.mode = crate::ui_state::OverlayMode::Calibrating;
        ui.progress_percent = 100.0;
        ui.cursor_blocked = false;
    });
    Ok((cycle_samples, screen_width, screen_height, total_bar_width))
}

/// Infer calibration from collected samples and return the calibration data.
/// This is a convenience wrapper around
/// [`infer_calibration_from_samples_with_ui_scaler_and_total_bar_width`].
pub fn infer_calibration(
    cycle_samples: &[Vec<i32>],
    screen_width: u32,
    screen_height: u32,
    ui_scaler: f64,
    total_bar_width: i32,
    calibration_time: f64,
) -> Result<ruler_core::analysis::calibration::CalibrationData, String> {
    let bar_width_frac = ruler_core::analysis::roi::cost_bar_width_frac_with_ui_scaler(
        screen_width as i32,
        screen_height as i32,
        ui_scaler,
    );
    infer_calibration_from_samples_with_ui_scaler_and_total_bar_width(
        cycle_samples,
        screen_width,
        screen_height,
        ui_scaler,
        total_bar_width,
        Some(bar_width_frac),
        calibration_time,
    )
}

// ---------------------------------------------------------------------------
// CalibrationProgress — reused from the old worker.rs, unchanged in behavior
// ---------------------------------------------------------------------------

#[derive(Debug)]
struct CalibrationProgress {
    total_bar_width: i32,
    initial_width: Option<i32>,
    last_percent: f32,
}

impl CalibrationProgress {
    fn new(total_bar_width: i32) -> Self {
        Self {
            total_bar_width: total_bar_width.max(1),
            initial_width: None,
            last_percent: 0.0,
        }
    }

    fn update(&mut self, current_width: i32, completed_cycles: usize, collecting: bool) -> f32 {
        let current = current_width.clamp(0, self.total_bar_width);
        let initial = *self.initial_width.get_or_insert(current);
        let wait_units = (self.total_bar_width - initial).max(0) as f32;
        let total_bar_width = self.total_bar_width as f32;
        let total_units = wait_units + CALIBRATION_CYCLES as f32 * total_bar_width;

        let completed_units = if collecting {
            let completed_cycles = completed_cycles.min(CALIBRATION_CYCLES);
            let current_cycle_units = if completed_cycles < CALIBRATION_CYCLES {
                current as f32
            } else {
                0.0
            };
            wait_units + completed_cycles as f32 * total_bar_width + current_cycle_units
        } else {
            (current - initial).clamp(0, self.total_bar_width) as f32
        };

        let percent = if total_units > 0.0 {
            completed_units / total_units * 100.0
        } else {
            0.0
        }
        .clamp(0.0, 100.0);

        self.last_percent = self.last_percent.max(percent);
        self.last_percent
    }
}

#[cfg(test)]
mod tests {
    use super::{CALIBRATION_CANCELLED, CalibrationProgress, wait_for_calibration_frame};
    use std::{
        cell::Cell,
        time::{Duration, Instant},
    };

    #[cfg(windows)]
    use ruler_core::pipeline::{
        ConsumerPipe,
        cursor::ConsumerPolicy,
        pipe::{FrameWait, PipeServer, write_wait},
    };
    #[cfg(windows)]
    use std::sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    };

    fn assert_near(actual: f32, expected: f32) {
        assert!(
            (actual - expected).abs() < 0.001,
            "expected {expected}, got {actual}"
        );
    }

    #[test]
    fn calibration_wait_cancels_while_frame_stream_is_idle() {
        let waits = Cell::new(0);
        let started = Instant::now();
        let result = wait_for_calibration_frame::<()>(
            |_| {
                waits.set(waits.get() + 1);
                std::thread::sleep(Duration::from_millis(10));
                Ok(None)
            },
            || waits.get() >= 3,
        );

        assert!(matches!(result, Err(ref error) if error == CALIBRATION_CANCELLED));
        assert_eq!(waits.get(), 3);
        assert!(started.elapsed() < Duration::from_secs(1));
    }

    #[cfg(windows)]
    #[test]
    fn calibration_cancels_when_inorder_pipe_only_sends_idle_heartbeats() {
        let server = Arc::new(PipeServer::new("calibration-cancel-test").unwrap());
        let pipe_name = server.pipe_name().to_string();
        let server_thread = {
            let server = Arc::clone(&server);
            std::thread::spawn(move || {
                let (mut pipe, policy, _) = server.accept().unwrap();
                assert_eq!(policy, ConsumerPolicy::InOrderCancellable);
                while write_wait(&mut pipe).is_ok() {
                    std::thread::sleep(Duration::from_millis(10));
                }
            })
        };
        let mut consumer =
            ConsumerPipe::connect(&pipe_name, ConsumerPolicy::InOrderCancellable, 0).unwrap();
        let cancel = Arc::new(AtomicBool::new(false));
        let cancel_for_test = Arc::clone(&cancel);
        let canceller = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(250));
            cancel.store(true, Ordering::SeqCst);
        });

        let started = Instant::now();
        let result = wait_for_calibration_frame(
            |timeout| {
                consumer
                    .recv_frame_timeout(timeout)
                    .map(|wait| match wait {
                        FrameWait::Frame(frame) => Some(frame),
                        FrameWait::Timeout => None,
                    })
                    .map_err(|error| error.to_string())
            },
            || cancel_for_test.load(Ordering::SeqCst),
        );

        assert!(matches!(result, Err(ref error) if error == CALIBRATION_CANCELLED));
        assert!(started.elapsed() < Duration::from_secs(2));
        drop(consumer);
        server.shutdown();
        server_thread.join().unwrap();
        canceller.join().unwrap();
    }

    #[test]
    fn calibration_wait_returns_next_frame_after_idle_polls() {
        let waits = Cell::new(0);
        let frame = wait_for_calibration_frame(
            |_| {
                let count = waits.get() + 1;
                waits.set(count);
                Ok((count >= 3).then_some(count))
            },
            || false,
        )
        .expect("frame arrives after idle polls");

        assert_eq!(frame, 3);
        assert_eq!(waits.get(), 3);
    }

    #[test]
    fn calibration_progress_counts_initial_remaining_bar_before_two_cycles() {
        let mut progress = CalibrationProgress::new(100);

        assert_near(progress.update(50, 0, false), 0.0);
        assert_near(progress.update(75, 0, false), 10.0);
        assert_near(progress.update(0, 0, true), 20.0);
        assert_near(progress.update(50, 0, true), 40.0);
        assert_near(progress.update(0, 1, true), 60.0);
        assert_near(progress.update(50, 1, true), 80.0);
        assert_near(progress.update(0, 2, true), 100.0);
    }

    #[test]
    fn calibration_progress_starts_at_zero_when_already_empty() {
        let mut progress = CalibrationProgress::new(100);

        assert_near(progress.update(0, 0, false), 0.0);
        assert_near(progress.update(50, 0, false), 16.666_668);
        assert_near(progress.update(0, 0, true), 33.333_336);
        assert_near(progress.update(0, 1, true), 66.666_67);
        assert_near(progress.update(0, 2, true), 100.0);
    }

    #[test]
    fn calibration_progress_does_not_go_backwards_on_width_jitter() {
        let mut progress = CalibrationProgress::new(100);

        assert_near(progress.update(50, 0, false), 0.0);
        assert_near(progress.update(80, 0, false), 12.0);
        assert_near(progress.update(70, 0, false), 12.0);
        assert_near(progress.update(0, 0, true), 20.0);
    }
}
