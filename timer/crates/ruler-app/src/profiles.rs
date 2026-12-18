use std::{
    fs, io,
    io::Write,
    path::{Path, PathBuf},
    sync::atomic::{AtomicU64, Ordering},
};

use ruler_core::analysis::calibration::CalibrationData;

use crate::{resources::ResourceLocator, ui_state::ProfileMenuItem};

#[derive(Clone, Debug)]
pub struct ProfileStore {
    calibration_dir: PathBuf,
}

impl ProfileStore {
    #[must_use]
    pub fn new(resources: &ResourceLocator) -> Self {
        Self {
            calibration_dir: resources.calibration_dir(),
        }
    }

    #[must_use]
    pub fn calibration_path(&self, filename: &str) -> PathBuf {
        self.calibration_dir.join(filename)
    }

    #[must_use]
    pub fn list(&self, active_profile: Option<&str>) -> Vec<ProfileMenuItem> {
        let _ = fs::create_dir_all(&self.calibration_dir);
        let mut profiles = Vec::new();
        let Ok(entries) = fs::read_dir(&self.calibration_dir) else {
            return profiles;
        };

        for entry in entries.flatten() {
            let path = entry.path();
            if path.extension().and_then(|value| value.to_str()) != Some("json") {
                continue;
            }
            if CalibrationData::from_file(&path).is_err() {
                continue;
            }
            let Some(filename) = path
                .file_name()
                .and_then(|value| value.to_str())
                .map(str::to_string)
            else {
                continue;
            };
            let (total_frames_str, resolution) = profile_details(&path);
            profiles.push(ProfileMenuItem {
                basename: calibration_basename(&filename),
                is_active: active_profile == Some(filename.as_str()),
                filename,
                total_frames_str,
                resolution,
            });
        }

        profiles.sort_by(|left, right| left.filename.cmp(&right.filename));
        profiles
    }

    pub fn delete(&self, filename: &str) -> std::io::Result<()> {
        fs::remove_file(self.validated_profile_path(filename)?)
    }

    pub fn rename(&self, old: &str, new_base: &str) -> std::io::Result<String> {
        let old_path = self.validated_profile_path(old)?;
        let suffix = old
            .split_once('_')
            .map(|(_, suffix)| suffix.to_string())
            .unwrap_or_else(|| "profile.json".to_string());
        let sanitized = sanitize_profile_base(new_base);
        let new_filename = format!("{sanitized}_{suffix}");
        fs::rename(old_path, self.calibration_path(&new_filename))?;
        Ok(new_filename)
    }

    fn validated_profile_path(&self, filename: &str) -> std::io::Result<PathBuf> {
        validate_profile_filename(filename)
            .map_err(|reason| io::Error::new(io::ErrorKind::InvalidInput, reason))?;
        Ok(self.calibration_path(filename))
    }

    pub fn save_calibration(
        &self,
        data: &CalibrationData,
        basename: &str,
    ) -> std::io::Result<String> {
        fs::create_dir_all(&self.calibration_dir)?;
        let sanitized = sanitize_profile_base(basename);
        let frame_counts = format!("{}f", frames_label(data.n_eff()));
        let filename = format!("{sanitized}_{frame_counts}.json");
        let contents = serde_json::to_string_pretty(data).map_err(io::Error::other)?;
        write_atomic(&self.calibration_path(&filename), contents.as_bytes())?;
        Ok(filename)
    }
}

/// Write `contents` to a sibling temp file in the same directory and atomically
/// rename it over `path`, so a failed write never truncates an existing
/// profile. The temp file uses a `.tmp` suffix (ignored by `list`) and is
/// removed on any failure.
fn write_atomic(path: &Path, contents: &[u8]) -> io::Result<()> {
    let parent = path
        .parent()
        .filter(|parent| !parent.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    let file_name = path
        .file_name()
        .and_then(|name| name.to_str())
        .unwrap_or("profile.json");
    static COUNTER: AtomicU64 = AtomicU64::new(0);
    let mut last_exists = None;
    for _ in 0..16 {
        let seq = COUNTER.fetch_add(1, Ordering::Relaxed);
        let temp = parent.join(format!(".{file_name}.tmp-{}-{seq}", std::process::id()));
        let mut file = match fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temp)
        {
            Ok(file) => file,
            Err(error) if error.kind() == io::ErrorKind::AlreadyExists => {
                last_exists = Some(error);
                continue;
            }
            Err(error) => return Err(error),
        };
        if let Err(error) = file.write_all(contents).and_then(|()| file.sync_all()) {
            drop(file);
            let _ = fs::remove_file(&temp);
            return Err(error);
        }
        drop(file);
        if let Err(error) = fs::rename(&temp, path) {
            let _ = fs::remove_file(&temp);
            return Err(error);
        }
        return Ok(());
    }
    Err(last_exists.unwrap_or_else(|| {
        io::Error::new(
            io::ErrorKind::AlreadyExists,
            "could not create unique temp file for profile",
        )
    }))
}

#[must_use]
pub fn calibration_basename(filename: &str) -> String {
    if let Some((base, _)) = filename.split_once('_') {
        base.to_string()
    } else {
        filename
            .strip_suffix(".json")
            .unwrap_or(filename)
            .to_string()
    }
}

fn profile_details(path: &Path) -> (String, String) {
    let Ok(data) = CalibrationData::from_file(path) else {
        return ("损坏".to_string(), "未知".to_string());
    };
    (
        format!("{}f", frames_label(data.n_eff())),
        "自适应".to_string(),
    )
}

/// Human-readable frames-per-cost label (e.g. `30`, `37.5`, `27.27`) for
/// calibration filenames and the profile menu. Trims trailing zeros.
fn frames_label(n_eff: f64) -> String {
    if !n_eff.is_finite() || n_eff <= 0.0 {
        return "0".to_string();
    }
    if (n_eff - n_eff.round()).abs() < 1e-6 {
        format!("{}", n_eff.round() as i64)
    } else {
        let s = format!("{n_eff:.4}");
        s.trim_end_matches('0').trim_end_matches('.').to_string()
    }
}

pub(crate) fn validate_profile_filename(filename: &str) -> Result<(), &'static str> {
    if filename.trim().is_empty() {
        return Err("must not be empty");
    }
    if filename != filename.trim() {
        return Err("must not have leading or trailing whitespace");
    }
    if filename.contains('/') || filename.contains('\\') {
        return Err("must be a single filename without directory separators");
    }
    if filename == ".." {
        return Err("must not be '..'");
    }
    if filename.contains(':') {
        return Err("must be a single filename without a drive prefix");
    }
    if !filename.ends_with(".json") || filename == ".json" {
        return Err("must be a single .json filename");
    }
    let mut components = Path::new(filename).components();
    if !matches!(
        (components.next(), components.next()),
        (Some(std::path::Component::Normal(_)), None)
    ) {
        return Err("must be a single filename within the calibration directory");
    }
    Ok(())
}

fn sanitize_profile_base(value: &str) -> String {
    let sanitized: String = value
        .chars()
        .map(|ch| {
            if matches!(ch, '\\' | '/' | ':' | '*' | '?' | '"' | '<' | '>' | '|') {
                '_'
            } else {
                ch
            }
        })
        .collect();
    let trimmed = sanitized.trim();
    if trimmed.is_empty() {
        "profile".to_string()
    } else {
        trimmed.to_string()
    }
}

#[cfg(test)]
mod tests {
    use super::{ProfileStore, validate_profile_filename};
    use std::{
        fs,
        path::PathBuf,
        time::{SystemTime, UNIX_EPOCH},
    };

    fn unique_temp_dir(prefix: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("clock after epoch")
            .as_nanos();
        std::env::temp_dir().join(format!("ruler_profiles_{prefix}_{nanos}"))
    }

    #[test]
    fn validates_single_json_profile_filenames() {
        for valid in ["sample_30f.json", "profile.json", "a_b.json"] {
            assert!(
                validate_profile_filename(valid).is_ok(),
                "expected valid filename: {valid}"
            );
        }

        for invalid in [
            "",
            " ",
            " sample.json",
            "sample.json ",
            "..",
            "../evil.json",
            "dir/evil.json",
            "dir\\evil.json",
            "/abs.json",
            "C:\\abs.json",
            "C:evil.json",
            "a/../b.json",
            ".json",
            "evil.txt",
            "evil.JSON",
        ] {
            assert!(
                validate_profile_filename(invalid).is_err(),
                "expected invalid filename: {invalid}"
            );
        }
    }

    #[test]
    fn delete_rejects_path_traversal_and_allows_calibration_file() {
        let root = unique_temp_dir("delete");
        let calibration_dir = root.join("calibration");
        fs::create_dir_all(&calibration_dir).expect("create calibration dir");
        let outside = root.join("outside.json");
        fs::write(&outside, "{}").expect("write outside profile");
        let inside = calibration_dir.join("sample_30f.json");
        fs::write(&inside, "{}").expect("write inside profile");
        let store = ProfileStore { calibration_dir };

        let error = store
            .delete("../outside.json")
            .expect_err("traversal delete should fail");
        assert_eq!(error.kind(), std::io::ErrorKind::InvalidInput);
        assert!(outside.exists());

        store
            .delete("sample_30f.json")
            .expect("delete valid profile");
        assert!(!inside.exists());

        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn rename_rejects_path_traversal_and_keeps_suffix_sanitization() {
        let root = unique_temp_dir("rename");
        let calibration_dir = root.join("calibration");
        fs::create_dir_all(&calibration_dir).expect("create calibration dir");
        let outside = root.join("outside_30f.json");
        fs::write(&outside, "{}").expect("write outside profile");
        let inside = calibration_dir.join("sample_30f.json");
        fs::write(&inside, "{}").expect("write inside profile");
        let store = ProfileStore {
            calibration_dir: calibration_dir.clone(),
        };

        let error = store
            .rename("../outside_30f.json", "renamed")
            .expect_err("traversal rename should fail");
        assert_eq!(error.kind(), std::io::ErrorKind::InvalidInput);
        assert!(outside.exists());

        let new_name = store
            .rename("sample_30f.json", "../renamed")
            .expect("rename valid profile");
        assert_eq!(new_name, ".._renamed_30f.json");
        assert!(!inside.exists());
        assert!(calibration_dir.join(&new_name).exists());

        let _ = fs::remove_dir_all(root);
    }
}
