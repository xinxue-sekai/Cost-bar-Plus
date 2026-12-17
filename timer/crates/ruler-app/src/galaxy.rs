//! The native panel and the OBS browser source use the same local sky.
//! Decode before starting the overlay, then rasterize only on layout changes.
use image::{imageops, RgbImage};
use std::path::Path;

#[derive(Clone, Debug, Default)]
pub(crate) struct Galaxy(Option<RgbImage>);

impl Galaxy {
    pub(crate) fn load(path: &Path) -> Self {
        let src = match image::open(path) {
            Ok(img) => img.into_rgb8(),
            Err(err) => {
                log::warn!("Using solid timer background: {err}");
                return Self::default();
            }
        };
        let (w, h) = src.dimensions();
        // Same as CSS background-size: cover; background-position: 50% 22%.
        let cw = w.min((h * 15 / 4).max(1));
        let ch = h.min((w * 4 / 15).max(1));
        let crop = imageops::crop_imm(&src, (w - cw) / 2, (h - ch) * 22 / 100, cw, ch);
        Self(Some(imageops::resize(
            &*crop,
            1050,
            280,
            imageops::FilterType::Triangle,
        )))
    }

    pub(crate) fn panel(&self, width: u32, height: u32) -> slint::Image {
        let Some(sky) = self.0.as_ref() else {
            return slint::Image::default();
        };
        let pixels = imageops::resize(sky, width, height, imageops::FilterType::Triangle);
        slint::Image::from_rgb8(
            slint::SharedPixelBuffer::<slint::Rgb8Pixel>::clone_from_slice(
                pixels.as_raw(),
                width,
                height,
            ),
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn galaxy_panel_resizes_and_falls_back() {
        let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../icons");
        let sky = Galaxy::load(&root.join("timer-galaxy.png"));
        for (w, h) in [(210, 56), (390, 104), (525, 140)] {
            let size = sky.panel(w, h).size();
            assert_eq!((size.width, size.height), (w, h));
        }
        assert_eq!(
            Galaxy::load(&root.join("missing-galaxy.png"))
                .panel(210, 56)
                .size()
                .width,
            0
        );
    }
}
