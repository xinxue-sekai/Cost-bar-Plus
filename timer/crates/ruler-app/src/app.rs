use std::fmt;

use ruler_core::RulerConfig;

use crate::{
    resources::ResourceLocator,
    target_discovery::{discover_targets, probe_candidate_once, TargetCandidate, TargetKind},
    worker::StartupStatus,
};

#[derive(Debug)]
pub struct StartupError {
    message: String,
}

impl StartupError {
    pub(crate) fn new(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
        }
    }
}

impl fmt::Display for StartupError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.message)
    }
}

impl std::error::Error for StartupError {}

/// Failure while resolving an `auto_select_target` configuration.
#[derive(Debug)]
pub(crate) enum AutoSelectError {
    MissingFingerprint,
    InvalidFingerprint,
    WindowProbeFailed,
    ProbeFailed(String),
}

impl AutoSelectError {
    pub(crate) fn is_recoverable_window(&self, capture_type: &str) -> bool {
        capture_type == "window" && matches!(self, Self::WindowProbeFailed)
    }

    pub(crate) fn message(&self) -> String {
        match self {
            Self::MissingFingerprint => {
                "auto_select_target is true but target_fingerprint is missing".to_string()
            }
            Self::InvalidFingerprint => {
                "auto_select_target has an invalid target_fingerprint".to_string()
            }
            Self::WindowProbeFailed => "目标游戏窗口暂时无法抓取，请稍后重试".to_string(),
            Self::ProbeFailed(error) => error.clone(),
        }
    }
}

/// The old fork shipped a v3 profile. Keep both the old file and the stored
/// preference intact. Map only the known, single 30-frame model.
pub(crate) fn apply_calibration_profile_migration(
    resources: &ResourceLocator,
    config: &mut RulerConfig,
) {
    let dir = resources.calibration_dir();
    let standard = "standard_30f.json";
    let use_standard = match config.active_calibration_profile.as_deref() {
        None | Some("") => true,
        Some(file) => std::fs::read(dir.join(file))
            .ok()
            .and_then(|b| serde_json::from_slice::<serde_json::Value>(&b).ok())
            .is_some_and(|v| {
                v == serde_json::json!({"format_version":3,"profiles":[{"total_frames":30}]})
            }),
    };
    if use_standard && dir.join(standard).is_file() {
        config.active_calibration_profile = Some(standard.to_string());
    }
}

pub(crate) fn determine_startup_status(resources: &ResourceLocator) -> StartupStatus {
    let config_path = resources.config_path();
    let config_path_text = config_path.display().to_string();

    if !config_path.exists() {
        return StartupStatus::missing(config_path_text);
    }

    let config = match RulerConfig::load_from_path(&config_path) {
        Ok(config) => config,
        Err(error) => return StartupStatus::invalid(config_path_text, error.to_string()),
    };
    log::info!("loaded config from '{}'", config_path.display());
    let config = apply_runtime_ui_scaler(config);

    match config.to_capture_config() {
        Ok(_) => StartupStatus::ready(config_path_text, config),
        Err(error) => StartupStatus::invalid(config_path_text, error.to_string()),
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
struct WindowFingerprint {
    executable: String,
    title: String,
    class_name: String,
}

fn parse_window_fingerprint(fingerprint: &str, config: &RulerConfig) -> Option<WindowFingerprint> {
    let rest = fingerprint.strip_prefix("window:")?;
    if let (Some(title), Some(class_name)) =
        (config.window_title.as_deref(), config.window_class.as_deref())
    {
        if !title.is_empty() && !class_name.is_empty() {
            let suffix = format!(":{title}:{class_name}");
            if let Some(executable) = rest.strip_suffix(&suffix) {
                if !executable.is_empty() {
                    return Some(WindowFingerprint {
                        executable: executable.to_string(),
                        title: title.to_string(),
                        class_name: class_name.to_string(),
                    });
                }
            }
        }
    }
    let mut parts = rest.rsplitn(3, ':');
    let class_name = parts.next()?;
    let title = parts.next()?;
    let executable = parts.next()?;
    if executable.is_empty() || class_name.is_empty() {
        return None;
    }
    Some(WindowFingerprint {
        executable: executable.to_string(),
        title: title.to_string(),
        class_name: class_name.to_string(),
    })
}

#[derive(Clone, Copy, Debug)]
struct WindowCandidateIdentity<'a> {
    executable: &'a str,
    title: &'a str,
    class_name: &'a str,
}

fn window_candidate_identity(candidate: &TargetCandidate) -> Option<WindowCandidateIdentity<'_>> {
    if candidate.kind != TargetKind::Windows || candidate.config.capture_type != "window" {
        return None;
    }
    let rest = candidate.fingerprint.strip_prefix("window:")?;
    let title = candidate.config.window_title.as_deref()?;
    let class_name = candidate.config.window_class.as_deref()?;
    if title.trim().is_empty() || class_name.is_empty() {
        return None;
    }
    let suffix = format!(":{title}:{class_name}");
    let executable = rest.strip_suffix(&suffix)?;
    if executable.is_empty() {
        return None;
    }
    Some(WindowCandidateIdentity {
        executable,
        title,
        class_name,
    })
}

fn is_trustworthy_arknights_window(candidate: &TargetCandidate) -> bool {
    if candidate.error.is_some() {
        return false;
    }
    let Some(identity) = window_candidate_identity(candidate) else {
        return false;
    };
    let unity_class = identity.class_name.eq_ignore_ascii_case("UnityWndClass")
        || identity.class_name.eq_ignore_ascii_case("UnityHwndClass");
    let title = identity.title.to_ascii_lowercase();
    let known_title = title.contains("明日方舟") || title.contains("arknights");
    candidate.config.window_handle.is_some() && (unity_class || known_title)
}

fn select_window_candidate<'a>(
    config: &RulerConfig,
    fingerprint: &str,
    candidates: &'a [TargetCandidate],
) -> Option<&'a TargetCandidate> {
    let saved = parse_window_fingerprint(fingerprint, config)?;
    let saved_handle = config.window_handle;
    let window_candidates: Vec<&'a TargetCandidate> = candidates
        .iter()
        .filter(|candidate| window_candidate_identity(candidate).is_some())
        .collect();
    if window_candidates.is_empty() {
        return None;
    }

    let exact: Vec<&'a TargetCandidate> = window_candidates
        .iter()
        .copied()
        .filter(|candidate| candidate.fingerprint == fingerprint)
        .collect();
    if !exact.is_empty() {
        if let Some(handle) = saved_handle {
            let mut matches = exact.iter().copied().filter(|candidate| {
                candidate.error.is_none() && candidate.config.window_handle == Some(handle)
            });
            if let Some(candidate) = matches.next() {
                if matches.next().is_none() {
                    return Some(candidate);
                }
            }
        }
        if exact.len() == 1 {
            let candidate = exact[0];
            if candidate.error.is_none() && candidate.config.window_handle.is_some() {
                return Some(candidate);
            }
        }
        return None;
    }

    let same_exe_class: Vec<&'a TargetCandidate> = window_candidates
        .iter()
        .copied()
        .filter(|candidate| {
            let Some(identity) = window_candidate_identity(candidate) else {
                return false;
            };
            identity.executable.eq_ignore_ascii_case(&saved.executable)
                && identity.class_name.eq_ignore_ascii_case(&saved.class_name)
                && identity.title != saved.title
        })
        .collect();
    if same_exe_class.is_empty() {
        return None;
    }

    // Safe fallback: the same known window handle, executable path and class.
    if let Some(handle) = saved_handle {
        let mut matches = same_exe_class.iter().copied().filter(|candidate| {
            candidate.error.is_none() && candidate.config.window_handle == Some(handle)
        });
        if let Some(candidate) = matches.next() {
            if matches.next().is_none() {
                return Some(candidate);
            }
        }
    }

    // Title changed with no unique trustworthy game window: refuse to guess.
    if same_exe_class.len() != 1 {
        return None;
    }
    let candidate = same_exe_class[0];
    is_trustworthy_arknights_window(candidate).then_some(candidate)
}

pub(crate) fn try_auto_select_config_typed(
    config: &RulerConfig,
) -> Result<Option<RulerConfig>, AutoSelectError> {
    let fingerprint = config
        .target_fingerprint
        .as_deref()
        .ok_or(AutoSelectError::MissingFingerprint)?;
    if fingerprint.trim().is_empty() {
        return Err(AutoSelectError::MissingFingerprint);
    }
    let window_target = config.capture_type == "window";
    if window_target && parse_window_fingerprint(fingerprint, config).is_none() {
        return Err(AutoSelectError::InvalidFingerprint);
    }
    let candidates = discover_targets(Some(config));
    let candidate = if window_target {
        select_window_candidate(config, fingerprint, &candidates)
    } else {
        candidates
            .iter()
            .find(|candidate| candidate.fingerprint == fingerprint)
    };
    let Some(candidate) = candidate else {
        return Ok(None);
    };
    let probe = probe_candidate_once(candidate);
    if let Some(error) = probe.error {
        return Err(if window_target {
            AutoSelectError::WindowProbeFailed
        } else {
            AutoSelectError::ProbeFailed(error)
        });
    }
    if probe.preview.is_none() {
        return Err(if window_target {
            AutoSelectError::WindowProbeFailed
        } else {
            AutoSelectError::ProbeFailed(
                "matching target did not produce a screenshot preview".to_string(),
            )
        });
    }
    if let Some(latency) = probe.latency {
        log::info!(
            "auto target screenshot probe ok: fingerprint={}, average_seed_ms={:.1}, class={:?}",
            probe.fingerprint,
            latency.as_secs_f64() * 1000.0,
            probe.latency_class
        );
    }

    Ok(Some(build_selected_config(config, candidate, probe.latency)))
}

fn build_selected_config(
    config: &RulerConfig,
    candidate: &TargetCandidate,
    latency: Option<std::time::Duration>,
) -> RulerConfig {
    let mut selected = candidate.config.clone();
    selected.auto_select_target = true;
    selected.window_handle = candidate.config.window_handle;
    selected.target_fingerprint = Some(candidate.fingerprint.clone());
    selected.active_calibration_profile = config.active_calibration_profile.clone();
    selected.frame_display_mode = config.frame_display_mode.clone();
    selected.language = config.language.clone();
    selected.overlay_pos_x = config.overlay_pos_x;
    selected.overlay_pos_y = config.overlay_pos_y;
    selected.overlay_scale = config.overlay_scale;
    selected.ui_scaler = config.ui_scaler;
    selected.uuid = config.uuid.clone();
    selected.telemetry_enabled = config.telemetry_enabled;
    selected.debug_recording_enabled = config.debug_recording_enabled;
    selected.debug_recording_video = config.debug_recording_video;
    selected.debug_recording_csv = config.debug_recording_csv;
    selected.trace_logging_enabled = config.trace_logging_enabled;
    selected.log_output_dir = config.log_output_dir.clone();
    selected.replay_video_path = config.replay_video_path.clone();
    selected.replay_fps = config.replay_fps;
    selected.screenshot_delay_ms = latency.map(|latency| latency.as_secs_f64() * 1000.0);
    selected
}

pub(crate) fn apply_runtime_ui_scaler(mut config: RulerConfig) -> RulerConfig {
    if config.capture_type != "window" {
        return config;
    }

    match crate::arknights_settings::read_pc_ui_scaler() {
        Ok(Some(ui_scaler)) => {
            let ui_scaler = ui_scaler.clamp(0.0, 1.0);
            log::info!("detected Arknights PC uiScaler={ui_scaler:.3} from registry");
            config.ui_scaler = Some(ui_scaler);
        }
        Ok(None) => {
            log::info!("Arknights PC uiScaler registry value not found; keeping existing value");
        }
        Err(error) => {
            log::warn!("failed to read Arknights PC uiScaler: {error}; keeping existing value");
        }
    }

    config
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::target_discovery::LatencyClass;

    fn config_from_json(value: serde_json::Value) -> RulerConfig {
        serde_json::from_value(value).expect("valid ruler config")
    }

    fn saved_window_config(
        handle: Option<isize>,
        path: &str,
        title: &str,
        class_name: &str,
    ) -> RulerConfig {
        config_from_json(serde_json::json!({
            "type": "window",
            "auto_select_target": true,
            "target_fingerprint": format!("window:{path}:{title}:{class_name}"),
            "window_handle": handle,
            "window_title": title,
            "window_class": class_name
        }))
    }

    fn window_candidate(
        handle: isize,
        path: &str,
        title: &str,
        class_name: &str,
    ) -> TargetCandidate {
        let fingerprint = format!("window:{path}:{title}:{class_name}");
        let config = config_from_json(serde_json::json!({
            "type": "window",
            "auto_select_target": true,
            "target_fingerprint": fingerprint,
            "window_handle": handle,
            "window_title": title,
            "window_class": class_name
        }));
        TargetCandidate {
            kind: TargetKind::Windows,
            fingerprint,
            name: "Windows Arknights".to_string(),
            detail: format!("{title} [{class_name}]"),
            config,
            latency: None,
            latency_class: LatencyClass::Unknown,
            preview: None,
            error: None,
        }
    }

    #[test]
    fn window_selection_prefers_saved_fingerprint_and_handle() {
        let path = r"c:\games\arknights.exe";
        let config = saved_window_config(Some(100), path, "明日方舟", "UnityWndClass");
        let fingerprint = config.target_fingerprint.clone().expect("fingerprint");
        let other_handle = window_candidate(200, path, "明日方舟", "UnityWndClass");
        let saved_handle = window_candidate(100, path, "明日方舟", "UnityWndClass");
        let selected_handle = select_window_candidate(
            &config,
            &fingerprint,
            &[other_handle, saved_handle],
        )
        .map(|candidate| candidate.config.window_handle);
        assert_eq!(selected_handle, Some(Some(100)));
    }

    #[test]
    fn reopen_exact_fingerprint_accepts_single_candidate_with_new_handle() {
        let path = r"c:\games\arknights.exe";
        let config = saved_window_config(Some(100), path, "明日方舟", "UnityWndClass");
        let fingerprint = config.target_fingerprint.clone().expect("fingerprint");
        let reopened = window_candidate(200, path, "明日方舟", "UnityWndClass");
        let selected_handle = select_window_candidate(&config, &fingerprint, &[reopened.clone()])
            .map(|candidate| candidate.config.window_handle);
        assert_eq!(selected_handle, Some(Some(200)));

        let saved = build_selected_config(&config, &reopened, None);
        assert_eq!(saved.window_handle, Some(200));
        assert_eq!(
            saved.target_fingerprint.as_deref(),
            Some(fingerprint.as_str())
        );
    }

    #[test]
    fn reopen_exact_candidates_fail_only_when_disambiguation_is_impossible() {
        let path = r"c:\games\arknights.exe";
        let config = saved_window_config(Some(100), path, "明日方舟", "UnityWndClass");
        let fingerprint = config.target_fingerprint.clone().expect("fingerprint");
        let first = window_candidate(200, path, "明日方舟", "UnityWndClass");
        let second = window_candidate(300, path, "明日方舟", "UnityWndClass");
        assert!(
            select_window_candidate(&config, &fingerprint, &[first.clone(), second.clone()])
                .is_none()
        );
        let saved_handle = window_candidate(100, path, "明日方舟", "UnityWndClass");
        let selected_handle =
            select_window_candidate(&config, &fingerprint, &[first, second, saved_handle])
                .map(|candidate| candidate.config.window_handle);
        assert_eq!(selected_handle, Some(Some(100)));
    }

    #[test]
    fn reopen_exact_candidate_requires_valid_handle_and_no_error() {
        let path = r"c:\games\arknights.exe";
        let config = saved_window_config(Some(100), path, "明日方舟", "UnityWndClass");
        let fingerprint = config.target_fingerprint.clone().expect("fingerprint");
        let mut no_handle = window_candidate(200, path, "明日方舟", "UnityWndClass");
        no_handle.config.window_handle = None;
        assert!(select_window_candidate(&config, &fingerprint, &[no_handle]).is_none());
        let mut failed = window_candidate(200, path, "明日方舟", "UnityWndClass");
        failed.error = Some("probe failed".to_string());
        assert!(select_window_candidate(&config, &fingerprint, &[failed]).is_none());
    }

    #[test]
    fn window_selection_recovers_unique_trusted_title_change() {
        let path = r"c:\games\arknights.exe";
        let config = saved_window_config(Some(100), path, "明日方舟", "UnityWndClass");
        let fingerprint = config.target_fingerprint.clone().expect("fingerprint");
        let changed = window_candidate(200, path, "明日方舟 - 新标题", "UnityWndClass");
        let selected_handle = select_window_candidate(&config, &fingerprint, &[changed])
            .map(|candidate| candidate.config.window_handle);
        assert_eq!(selected_handle, Some(Some(200)));
    }

    #[test]
    fn window_selection_falls_back_to_known_handle_when_trust_is_unclear() {
        let path = r"c:\games\arknights.exe";
        let config = saved_window_config(Some(100), path, "旧标题", "HelperClass");
        let fingerprint = config.target_fingerprint.clone().expect("fingerprint");
        let untrusted = window_candidate(200, path, "新标题", "HelperClass");
        assert!(
            select_window_candidate(&config, &fingerprint, &[untrusted]).is_none()
        );
        let known_handle = window_candidate(100, path, "新标题", "HelperClass");
        let selected_handle = select_window_candidate(&config, &fingerprint, &[known_handle])
            .map(|candidate| candidate.config.window_handle);
        assert_eq!(selected_handle, Some(Some(100)));
    }

    #[test]
    fn window_selection_does_not_pick_among_multiple_changed_title_candidates() {
        let path = r"c:\games\arknights.exe";
        let config = saved_window_config(Some(100), path, "旧标题", "UnityWndClass");
        let fingerprint = config.target_fingerprint.clone().expect("fingerprint");
        let first = window_candidate(200, path, "Arknights A", "UnityWndClass");
        let second = window_candidate(300, path, "Arknights B", "UnityWndClass");
        assert!(
            select_window_candidate(&config, &fingerprint, &[first.clone(), second.clone()])
                .is_none()
        );
        let known_handle = window_candidate(100, path, "Arknights A", "UnityWndClass");
        let selected_handle = select_window_candidate(
            &config,
            &fingerprint,
            &[first, second, known_handle],
        )
        .map(|candidate| candidate.config.window_handle);
        assert_eq!(selected_handle, Some(Some(100)));
    }

    #[test]
    fn window_selection_ignores_other_windows_and_capture_kinds() {
        let path = r"c:\games\arknights.exe";
        let config = saved_window_config(Some(100), path, "明日方舟", "UnityWndClass");
        let fingerprint = config.target_fingerprint.clone().expect("fingerprint");
        let other_exe =
            window_candidate(100, r"c:\other\arknights.exe", "明日方舟", "UnityWndClass");
        let other_class = window_candidate(100, path, "明日方舟", "OtherClass");
        assert!(
            select_window_candidate(&config, &fingerprint, &[other_exe, other_class]).is_none()
        );
        let mut other_kind = window_candidate(100, path, "明日方舟", "UnityWndClass");
        other_kind.kind = TargetKind::MuMu;
        assert!(
            select_window_candidate(&config, &fingerprint, &[other_kind]).is_none()
        );
    }

    #[test]
    fn missing_blank_or_invalid_fingerprint_stays_non_recoverable() {
        let missing = config_from_json(serde_json::json!({
            "type": "window",
            "auto_select_target": true
        }));
        let error = try_auto_select_config_typed(&missing).expect_err("missing fingerprint");
        assert!(matches!(error, AutoSelectError::MissingFingerprint));
        assert!(!error.is_recoverable_window("window"));

        let blank = config_from_json(serde_json::json!({
            "type": "window",
            "auto_select_target": true,
            "target_fingerprint": "   "
        }));
        let error = try_auto_select_config_typed(&blank).expect_err("blank fingerprint");
        assert!(matches!(error, AutoSelectError::MissingFingerprint));
        assert!(!error.is_recoverable_window("window"));

        let invalid = config_from_json(serde_json::json!({
            "type": "window",
            "auto_select_target": true,
            "target_fingerprint": "window:broken"
        }));
        let error = try_auto_select_config_typed(&invalid).expect_err("invalid fingerprint");
        assert!(matches!(error, AutoSelectError::InvalidFingerprint));
        assert!(!error.is_recoverable_window("window"));
    }
}
