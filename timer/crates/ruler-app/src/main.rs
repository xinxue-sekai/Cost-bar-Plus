#![cfg_attr(all(windows, not(debug_assertions)), windows_subsystem = "windows")]

mod analyzer_consumer;
mod api;
mod bridge;
mod stall_clock;
mod app;
mod arknights_settings;
mod calibration;
mod commands;
mod config_wizard;
mod debug_recorder;
mod fonts;
mod galaxy;
mod i18n;
mod icons;
mod logging;
mod menu;
mod overlay;
#[cfg(windows)]
mod pc_cursor_guard;
mod probe_capture;
mod profiles;
mod resources;
#[cfg(windows)]
mod slint_win;
mod target_discovery;
mod telemetry;
mod tray;
mod ui;
mod ui_state;
mod update_check;
mod worker;

use app::RulerApp;
use logging::LoggingRuntime;
use resources::ResourceLocator;

pub(crate) const ICU_PROVIDER_ERROR_LOG_TARGET: &str = "icu_provider::error";

fn main() {
    enable_dpi_awareness();
    let debug = std::env::args().any(|a| a == "--debug" || a == "-d");
    let resources = ResourceLocator::new();
    let logging = match LoggingRuntime::init(&resources) {
        Ok(logging) => logging,
        Err(error) => {
            eprintln!("failed to initialize file logging: {error}");
            std::process::exit(1);
        }
    };

    if let Err(error) = run(debug, resources, logging) {
        log::error!("ruler-app failed to start: {error}");
        std::process::exit(1);
    }
}

#[cfg(windows)]
fn enable_dpi_awareness() {
    use windows::Win32::UI::HiDpi::{
        SetProcessDpiAwarenessContext, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2,
    };

    unsafe {
        let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }
}

#[cfg(not(windows))]
fn enable_dpi_awareness() {}

fn run(
    debug: bool,
    resources: ResourceLocator,
    logging: LoggingRuntime,
) -> Result<(), app::StartupError> {
    log::info!("bootstrapping ruler-app for Windows runtime (debug={debug})");

    // Resolve adb early so any subsequent adb call (capture backend, Android
    // settings guard, target discovery, first-launch wizard) sees the same
    // cached executable. Mirrors the MaaFramework pattern: try `adb` on PATH
    // first, then fall back to the bundled adb.exe from a running MuMu /
    // LDPlayer emulator.
    #[cfg(windows)]
    {
        let candidates = target_discovery::discover_emulator_adb_paths();
        match ruler_core::capture::adb_resolver::resolve_adb_with(&candidates) {
            Some(exe) => log::info!(
                "adb resolved at startup: {} (from_path={})",
                exe.path(),
                exe.from_path()
            ),
            None => log::warn!(
                "adb could not be resolved at startup; first-launch wizard \
                 will report it as unavailable"
            ),
        }
    }
    #[cfg(not(windows))]
    {
        let _ = ruler_core::capture::adb_resolver::resolve_adb_with(&[]);
    }

    let app = RulerApp::build(debug, resources, logging)?;
    app.run()
}
