//! Single-process WinForms runtime for Ruler.
//!
//! The default build produces a C ABI cdylib (`ruler_timer.dll`) that is
//! loaded and driven by the WinForms host. The old Slint desktop window,
//! wizard, binary and example sources are kept as non-compiled reference files
//! outside the active build graph; no legacy UI feature is exposed.

pub(crate) const ICU_PROVIDER_ERROR_LOG_TARGET: &str = "icu_provider::error";

mod analyzer_consumer;
mod api;
mod app;
mod arknights_settings;
mod bridge;
mod calibration;
mod commands;
mod debug_recorder;
mod logging;
mod profiles;
mod probe_capture;
mod resources;
mod stall_clock;
mod target_discovery;
mod telemetry;
mod ui_state;
mod wf;
mod worker;

#[cfg(windows)]
mod pc_cursor_guard;
