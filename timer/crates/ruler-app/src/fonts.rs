//! Rounded SC with tabular Lilita One numerals, see fonts/ licenses.
const REGULAR: &[u8] = include_bytes!("../assets/fonts/RulerRounded-Regular.ttf");
const BOLD: &[u8] = include_bytes!("../assets/fonts/RulerRounded-Bold.ttf");
pub fn register_bundled_fonts() {
    use slint::fontique_08::fontique::Blob;

    let mut collection = slint::fontique_08::shared_collection();
    for face in [REGULAR, BOLD] {
        let blob = Blob::new(std::sync::Arc::new(face.to_vec()));
        let registered = collection.register_fonts(blob, None);
        if registered.is_empty() {
            log::warn!("failed to register a bundled rounded face");
        }
    }
}
