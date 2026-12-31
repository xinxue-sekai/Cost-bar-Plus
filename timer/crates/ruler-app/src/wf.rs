//! Stable C ABI for the WinForms single-process host.
//!
//! All functions are called serially from the same background host thread
//! (no handle/singleton across threads), return `i32` with `0` for success and
//! negative values for failure, and catch panics at the boundary.

use std::{
    panic::{catch_unwind, AssertUnwindSafe},
    sync::{mpsc::Sender, Arc, Mutex, MutexGuard, OnceLock},
    time::Duration,
};

use serde::Serialize;

use crate::{
    api::{protocol::parse_client_request, ApiRuntime},
    app,
    commands::UiCommand,
    logging::LoggingRuntime,
    resources::ResourceLocator,
    telemetry,
    ui_state::{OverlayMode, ResetKind, UiSnapshot},
    worker::{SharedAppState, StartupStatus, WorkerRuntime},
};

const MAX_PIXELS_BYTES: usize = 2560 * 720 * 4;
const MAX_COMMAND_BYTES: usize = 1024 * 1024;

struct RuntimeState {
    state: Arc<SharedAppState>,
    worker: Option<WorkerRuntime>,
    api: Option<ApiRuntime>,
    command_tx: Sender<UiCommand>,
}

static RUNTIME: Mutex<Option<RuntimeState>> = Mutex::new(None);
static LOGGING: OnceLock<Result<LoggingRuntime, String>> = OnceLock::new();
static ADB_INIT: OnceLock<()> = OnceLock::new();

fn lock_runtime() -> MutexGuard<'static, Option<RuntimeState>> {
    RUNTIME
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

fn logging_once(resources: &ResourceLocator) -> Result<&'static LoggingRuntime, String> {
    let entry = LOGGING.get_or_init(|| LoggingRuntime::init(resources));
    match entry {
        Ok(logging) => Ok(logging),
        Err(error) => Err(format!("初始化日志失败：{error}")),
    }
}

fn init_adb_once() {
    ADB_INIT.get_or_init(|| {
        let candidates = crate::target_discovery::discover_emulator_adb_paths();
        match ruler_core::capture::adb_resolver::resolve_adb_with(&candidates) {
            Some(exe) => log::info!(
                "adb resolved at startup: {} (from_path={})",
                exe.path(),
                exe.from_path()
            ),
            None => log::warn!("adb could not be resolved at startup"),
        }
    });
}

fn write_error(error: *mut u8, cap: i32, message: &str) {
    if error.is_null() || cap <= 0 {
        return;
    }
    let cap = cap as usize;
    let bytes = message.as_bytes();
    let max = cap.saturating_sub(1);
    let len = bytes.len().min(max);
    let dst = unsafe { std::slice::from_raw_parts_mut(error, cap) };
    dst[..len].copy_from_slice(&bytes[..len]);
    dst[len] = 0;
}

fn error_text_for_startup(status: &StartupStatus) -> String {
    if status.phase.contains("missing") {
        format!("缺少配置文件：{}", status.config_path)
    } else {
        format!("配置文件无效（{}）：{}", status.config_path, status.detail)
    }
}

enum StartFailure {
    Other(String),
    WindowRecoverable(String),
}

impl StartFailure {
    fn message(&self) -> &str {
        match self {
            Self::Other(message) | Self::WindowRecoverable(message) => message,
        }
    }

    fn code(&self) -> i32 {
        match self {
            Self::Other(_) => -1,
            Self::WindowRecoverable(_) => -5,
        }
    }
}

impl From<String> for StartFailure {
    fn from(message: String) -> Self {
        Self::Other(message)
    }
}

fn start_impl() -> Result<(), StartFailure> {
    let mut guard = lock_runtime();
    if guard.is_some() {
        return Ok(());
    }

    let resources = ResourceLocator::new();
    let logging = logging_once(&resources)?;
    init_adb_once();

    let initial = app::determine_startup_status(&resources);
    let Some(mut config) = initial.loaded_config.clone() else {
        return Err(error_text_for_startup(&initial).into());
    };
    app::apply_calibration_profile_migration(&resources, &mut config);

    if config.capture_type != "replay" && config.auto_select_target {
        let window_target = config.capture_type == "window";
        match app::try_auto_select_config_typed(&config) {
            Ok(Some(mut selected)) => {
                telemetry::ensure_config_uuid(&mut selected);
                selected
                    .save_to_path(resources.config_path())
                    .map_err(|error| format!("保存自动选择配置失败：{error}"))?;
                config = app::apply_runtime_ui_scaler(selected);
            }
            Ok(None) => {
                return Err(if window_target {
                    StartFailure::WindowRecoverable(
                        "未找到目标游戏窗口，请等待窗口恢复".to_string(),
                    )
                } else {
                    StartFailure::Other(format!(
                        "未找到匹配的目标窗口（target_fingerprint={}），请重新选择游戏窗口",
                        config.target_fingerprint.as_deref().unwrap_or("无")
                    ))
                });
            }
            Err(error) => {
                let message = format!("自动选择目标失败：{}", error.message());
                return Err(if error.is_recoverable_window(&config.capture_type) {
                    StartFailure::WindowRecoverable(message)
                } else {
                    StartFailure::Other(message)
                });
            }
        }
    }

    logging.apply_trace_setting(config.trace_logging_enabled);

    let startup = StartupStatus::ready(resources.config_path().display().to_string(), config);
    let state = Arc::new(SharedAppState::default());
    state.update_startup_status(&startup);

    crate::bridge::reset();

    let (command_tx, command_rx) = std::sync::mpsc::channel();
    let api = ApiRuntime::new(Arc::clone(&state), command_tx.clone());
    let worker = match WorkerRuntime::spawn_from_startup(
        Arc::clone(&state),
        startup,
        resources,
        logging.session_dir(),
        command_rx,
        Duration::from_millis(6),
    ) {
        Ok(worker) => worker,
        Err(error) => return Err(format!("启动后台工作线程失败：{error}").into()),
    };

    log::info!("WinForms runtime started");
    *guard = Some(RuntimeState {
        state,
        worker: Some(worker),
        api: Some(api),
        command_tx,
    });
    Ok(())
}

fn teardown(mut runtime: RuntimeState) {
    runtime.state.request_cancel_calibration();
    let _ = runtime.command_tx.send(UiCommand::Exit);
    drop(runtime.worker.take());
    drop(runtime.api.take());
    drop(runtime.command_tx);
    crate::bridge::reset();
}

fn stop_impl() -> Result<(), String> {
    let runtime = {
        let mut guard = lock_runtime();
        guard.take()
    };
    if let Some(runtime) = runtime {
        teardown(runtime);
    }
    Ok(())
}

#[derive(Serialize)]
struct StatusProfile<'a> {
    filename: &'a str,
    basename: &'a str,
    active: bool,
}

#[derive(Serialize)]
struct StatusPayload<'a> {
    mode: &'static str,
    message: String,
    time: String,
    frame: String,
    total: String,
    lap: Option<i32>,
    undo: bool,
    cycle: i32,
    progress: f32,
    blocked: bool,
    scale: i32,
    #[serde(rename = "displayMode")]
    display_mode: &'static str,
    profiles: Vec<StatusProfile<'a>>,
    #[serde(rename = "resetPulse")]
    reset_pulse: u32,
    #[serde(rename = "resetKind")]
    reset_kind: &'static str,
}

fn mode_name(mode: &OverlayMode) -> &'static str {
    match mode {
        OverlayMode::Booting => "Booting",
        OverlayMode::Idle => "Idle",
        OverlayMode::PreCalibration => "PreCalibration",
        OverlayMode::Calibrating => "Calibrating",
        OverlayMode::Running => "Running",
        OverlayMode::Error => "Error",
    }
}

fn reset_kind_name(kind: ResetKind) -> &'static str {
    match kind {
        ResetKind::Manual => "Manual",
        ResetKind::Auto => "Auto",
    }
}

fn status_json() -> String {
    let snapshot = {
        let guard = lock_runtime();
        match guard.as_ref() {
            Some(runtime) => runtime.state.snapshot(),
            None => SharedAppState::default().snapshot(),
        }
    };
    let ui: UiSnapshot = snapshot.ui;
    let payload = StatusPayload {
        mode: mode_name(&ui.mode),
        message: ui.message,
        time: ui.time_str,
        frame: ui.display_frame,
        total: ui.display_total,
        lap: ui.lap_frames,
        undo: ui.can_undo_reset,
        cycle: ui.total_frames_in_cycle,
        progress: if ui.progress_percent.is_finite() {
            ui.progress_percent
        } else {
            0.0
        },
        blocked: ui.cursor_blocked,
        scale: i32::from(ui.overlay_scale_pct),
        display_mode: ui.display_mode.as_config(),
        profiles: ui
            .profiles
            .iter()
            .map(|profile| StatusProfile {
                filename: &profile.filename,
                basename: &profile.basename,
                active: profile.is_active,
            })
            .collect(),
        reset_pulse: ui.reset_pulse,
        reset_kind: reset_kind_name(ui.reset_kind),
    };
    serde_json::to_string(&payload).unwrap_or_else(|error| {
        log::error!("failed to encode status payload: {error}");
        "{\"mode\":\"Error\",\"message\":\"status encode failed\",\"time\":\"00:00:00\",\"frame\":\"--\",\"total\":\"/--\",\"lap\":null,\"undo\":false,\"cycle\":0,\"progress\":0.0,\"blocked\":false,\"scale\":100,\"displayMode\":\"0_to_n-1\",\"profiles\":[],\"resetPulse\":0,\"resetKind\":\"Manual\"}".to_string()
    })
}

fn start_boundary(error: *mut u8, cap: i32) -> i32 {
    if cap < 0 || (cap > 0 && error.is_null()) {
        return -2;
    }
    match start_impl() {
        Ok(()) => 0,
        Err(failure) => write_start_failure(error, cap, &failure),
    }
}

fn write_start_failure(error: *mut u8, cap: i32, failure: &StartFailure) -> i32 {
    let message = failure.message();
    log::error!("ruler_start failed: {message}");
    write_error(error, cap, message);
    failure.code()
}

fn poll_boundary(req: u8, header: *mut i32, pixels: *mut u8, cap: i32) -> i32 {
    if header.is_null() || cap < 0 || cap as usize > MAX_PIXELS_BYTES {
        return -2;
    }
    if cap > 0 && pixels.is_null() {
        return -2;
    }
    let guard = lock_runtime();
    let Some(runtime) = guard.as_ref() else {
        return -3;
    };
    if runtime.state.should_exit() {
        return 1;
    }
    let header = unsafe { &mut *(header as *mut [i32; 12]) };
    let pixel_slice: &mut [u8] = if cap == 0 {
        &mut []
    } else {
        unsafe { std::slice::from_raw_parts_mut(pixels, cap as usize) }
    };
    let result = crate::bridge::poll(req, header, pixel_slice);
    if runtime.state.should_exit() {
        return 1;
    }
    match result {
        Ok(()) => 0,
        Err(error) => {
            log::warn!("bridge poll failed: {error}");
            -1
        }
    }
}

fn status_boundary(out: *mut u8, cap: i32) -> i32 {
    if out.is_null() || cap <= 0 {
        return -2;
    }
    let json = status_json();
    let bytes = json.as_bytes();
    let cap = cap as usize;
    if bytes.len() > cap {
        return -1;
    }
    let dst = unsafe { std::slice::from_raw_parts_mut(out, cap) };
    dst[..bytes.len()].copy_from_slice(bytes);
    if bytes.len() < cap {
        dst[bytes.len()] = 0;
    }
    bytes.len() as i32
}

fn command_boundary(json: *const u8, len: i32) -> i32 {
    if json.is_null() || len <= 0 || len as usize > MAX_COMMAND_BYTES {
        return -2;
    }
    let bytes = unsafe { std::slice::from_raw_parts(json, len as usize) };
    let Ok(text) = std::str::from_utf8(bytes) else {
        return -2;
    };
    let request = match parse_client_request(text) {
        Ok(request) => request,
        Err(error) => {
            log::warn!(
                "ruler_command rejected request: {}: {}",
                error.code,
                error.message
            );
            return -1;
        }
    };
    let guard = lock_runtime();
    let Some(runtime) = guard.as_ref() else {
        return -3;
    };
    match request.action {
        crate::api::protocol::ClientAction::SendCommand(command) => {
            match runtime.command_tx.send(command) {
                Ok(()) => 0,
                Err(error) => {
                    log::warn!("ruler_command send failed: {error}");
                    -1
                }
            }
        }
        crate::api::protocol::ClientAction::CancelCalibration => {
            runtime.state.request_cancel_calibration();
            0
        }
        crate::api::protocol::ClientAction::Exit => {
            runtime.state.request_cancel_calibration();
            match runtime.command_tx.send(UiCommand::Exit) {
                Ok(()) => 0,
                Err(error) => {
                    log::warn!("ruler_command exit send failed: {error}");
                    -1
                }
            }
        }
        crate::api::protocol::ClientAction::GetSnapshot
        | crate::api::protocol::ClientAction::GetFrame { .. } => -1,
    }
}

/// Start the capture/API/worker runtime. Returns 0 on success (idempotent if
/// already running), negative on failure with a UTF-8 NUL-terminated Chinese
/// error message written to `error`. Returns -5 when an auto-selected PC
/// window target is temporarily unavailable or fails its capture probe.
#[no_mangle]
pub extern "C" fn ruler_start(error: *mut u8, cap: i32) -> i32 {
    match catch_unwind(AssertUnwindSafe(|| start_boundary(error, cap))) {
        Ok(code) => code,
        Err(_) => {
            write_error(error, cap, "启动过程中发生内部错误");
            -4
        }
    }
}

/// Stop the runtime. Idempotent; returns 0.
#[no_mangle]
pub extern "C" fn ruler_stop() -> i32 {
    match catch_unwind(AssertUnwindSafe(|| match stop_impl() {
        Ok(()) => 0,
        Err(message) => {
            log::error!("ruler_stop failed: {message}");
            -1
        }
    })) {
        Ok(code) => code,
        Err(_) => -4,
    }
}

/// Pull a frame via the bridge. Returns 0 on success, 1 when exit was
/// requested, negative on failure. `header` is 12 x i32, `pixels` is at most
/// 2560*720*4 bytes.
#[no_mangle]
pub extern "C" fn ruler_poll(req: u8, header: *mut i32, pixels: *mut u8, cap: i32) -> i32 {
    match catch_unwind(AssertUnwindSafe(|| {
        poll_boundary(req, header, pixels, cap)
    })) {
        Ok(code) => code,
        Err(_) => {
            log::error!("ruler_poll caught panic");
            -4
        }
    }
}

/// Write the UI status JSON as UTF-8 into `out`, returning its byte length.
#[no_mangle]
pub extern "C" fn ruler_status(out: *mut u8, cap: i32) -> i32 {
    match catch_unwind(AssertUnwindSafe(|| status_boundary(out, cap))) {
        Ok(code) => code,
        Err(_) => {
            log::error!("ruler_status caught panic");
            -4
        }
    }
}

/// Execute an API-compatible JSON command (existing API command names and
/// parameters). Returns 0 on success, negative on failure.
#[no_mangle]
pub extern "C" fn ruler_command(json: *const u8, len: i32) -> i32 {
    match catch_unwind(AssertUnwindSafe(|| command_boundary(json, len))) {
        Ok(code) => code,
        Err(_) => {
            log::error!("ruler_command caught panic");
            -4
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn status_json_has_exact_contract_fields() {
        let value: serde_json::Value = serde_json::from_str(&status_json()).expect("valid json");
        let object = value.as_object().expect("object");
        let mut keys: Vec<&str> = object.keys().map(String::as_str).collect();
        keys.sort_unstable();
        let mut expected = vec![
            "mode",
            "message",
            "time",
            "frame",
            "total",
            "lap",
            "undo",
            "cycle",
            "progress",
            "blocked",
            "scale",
            "displayMode",
            "profiles",
            "resetPulse",
            "resetKind",
        ];
        expected.sort_unstable();
        assert_eq!(keys, expected);
        assert_eq!(value["mode"], "Booting");
        assert!(value["lap"].is_null());
        assert_eq!(value["resetPulse"], 0);
        assert!(value["profiles"].is_array());
        assert!(value["scale"].is_i64());
        assert!(value["progress"].is_f64() || value["progress"].is_i64());
    }

    #[test]
    fn abi_guards_reject_null_and_bad_lengths() {
        let mut buffer = [0_u8; 1024];
        let rc = ruler_status(buffer.as_mut_ptr(), buffer.len() as i32);
        assert!(rc > 0);
        let len = rc as usize;
        assert_eq!(buffer[len - 1], b'}');
        assert_eq!(buffer[len], 0);
        assert!(ruler_status(std::ptr::null_mut(), 16) < 0);
        assert!(ruler_status(buffer.as_mut_ptr(), 4) < 0);
        assert!(ruler_status(buffer.as_mut_ptr(), 0) < 0);

        let mut header = [0_i32; 12];
        assert!(ruler_poll(b'F', std::ptr::null_mut(), buffer.as_mut_ptr(), 16) < 0);
        assert!(ruler_poll(b'F', header.as_mut_ptr(), std::ptr::null_mut(), 16) < 0);
        assert!(ruler_poll(b'F', header.as_mut_ptr(), buffer.as_mut_ptr(), -1) < 0);
        assert!(
            ruler_poll(
                b'F',
                header.as_mut_ptr(),
                buffer.as_mut_ptr(),
                (MAX_PIXELS_BYTES + 1) as i32
            ) < 0
        );
        assert!(ruler_poll(b'F', header.as_mut_ptr(), buffer.as_mut_ptr(), 16) < 0);

        let command = br#"{"type":"resetTimer"}"#;
        assert!(ruler_command(std::ptr::null(), 10) < 0);
        assert!(ruler_command(command.as_ptr(), 0) < 0);
        assert!(ruler_command(command.as_ptr(), -1) < 0);
        assert!(ruler_command(command.as_ptr(), command.len() as i32) < 0);
        let bad = br#"{"type":"noSuchCommand"}"#;
        assert!(ruler_command(bad.as_ptr(), bad.len() as i32) < 0);

        assert_eq!(ruler_stop(), 0);
        assert!(ruler_start(std::ptr::null_mut(), 16) < 0);
    }

    #[test]
    fn window_recoverable_failure_returns_minus_five_without_fingerprint() {
        let failure = StartFailure::WindowRecoverable(
            "未找到目标游戏窗口，请等待窗口恢复".to_string(),
        );
        let mut buffer = [0_u8; 128];
        let rc = write_start_failure(buffer.as_mut_ptr(), buffer.len() as i32, &failure);
        assert_eq!(rc, -5);
        let len = buffer
            .iter()
            .position(|byte| *byte == 0)
            .expect("nul terminated");
        let text = std::str::from_utf8(&buffer[..len]).expect("utf8");
        assert!(!text.contains("window:"));
        assert!(!text.contains("target_fingerprint"));
        assert!(!text.contains('\\'));
        assert_eq!(StartFailure::Other("x".to_string()).code(), -1);
    }

    #[test]
    fn only_window_probe_failure_is_recoverable() {
        assert!(app::AutoSelectError::WindowProbeFailed.is_recoverable_window("window"));
        assert!(!app::AutoSelectError::WindowProbeFailed.is_recoverable_window("mumu"));
        assert!(!app::AutoSelectError::MissingFingerprint.is_recoverable_window("window"));
    }
}
