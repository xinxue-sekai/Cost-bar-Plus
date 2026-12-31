//! Offline visual preview of the HUD + menu: renders the Slint components to PNGs
//! using the software renderer (no Win32 window), so layout/colors/typography can
//! be eyeballed without launching the full app + capture backend.
//!
//! Run with: cargo run -p ruler-app --example hud_preview

slint::include_modules!();

#[path = "../src/fonts.rs"]
mod fonts;
#[path = "../src/galaxy.rs"]
mod galaxy;

use std::cell::RefCell;
use std::rc::Rc;

use slint::platform::{
    software_renderer::{
        MinimalSoftwareWindow, PremultipliedRgbaColor, RepaintBufferType, SoftwareRenderer,
        TargetPixel,
    },
    Platform, WindowAdapter, WindowEvent,
};
use slint::{ComponentHandle, ModelRc, PhysicalSize, PlatformError, VecModel};

/// Opaque preview pixel that composites the (partly translucent) HUD over a
/// representative game-ish backdrop so the panel translucency is visible.
#[derive(Clone, Copy)]
struct PreviewPixel {
    r: u8,
    g: u8,
    b: u8,
}

impl TargetPixel for PreviewPixel {
    fn blend(&mut self, c: PremultipliedRgbaColor) {
        let inv = (u8::MAX - c.alpha) as u16;
        self.r = (self.r as u16 * inv / 255) as u8 + c.red;
        self.g = (self.g as u16 * inv / 255) as u8 + c.green;
        self.b = (self.b as u16 * inv / 255) as u8 + c.blue;
    }
    fn from_rgb(r: u8, g: u8, b: u8) -> Self {
        Self { r, g, b }
    }
    fn background() -> Self {
        Self {
            r: 64,
            g: 74,
            b: 68,
        }
    }
}

/// Factory platform: each component instantiation gets a brand-new window, so we
/// can preview multiple top-level components (HUD + menu) in one process. This
/// mirrors the multi-window platform used by the real overlay.
struct PreviewPlatform {
    last: Rc<RefCell<Option<Rc<MinimalSoftwareWindow>>>>,
}

impl Platform for PreviewPlatform {
    fn create_window_adapter(&self) -> Result<Rc<dyn WindowAdapter>, PlatformError> {
        let window = MinimalSoftwareWindow::new(RepaintBufferType::NewBuffer);
        *self.last.borrow_mut() = Some(window.clone());
        Ok(window)
    }
}

fn render_png(window: &Rc<MinimalSoftwareWindow>, w: usize, h: usize, path: &str) {
    let mut buffer = vec![PreviewPixel::from_rgb(64, 74, 68); w * h];
    // Pump real time so opacity cross-fades settle before we capture.
    for _ in 0..28 {
        std::thread::sleep(std::time::Duration::from_millis(16));
        slint::platform::update_timers_and_animations();
        window.draw_if_needed(|renderer: &SoftwareRenderer| {
            buffer.fill(PreviewPixel::from_rgb(64, 74, 68));
            renderer.render(buffer.as_mut_slice(), w);
        });
    }

    // Offline-only crop: drop the idle hover-toolbar band below the content
    // (same idea as the pure-timer previews cropping to the 56px panel).
    let crop_logical = match path {
        "hud_running.png" | "hud_waiting.png" | "hud_max.png" => Some(56.0),
        "hud_assist_hint.png" => Some(144.0), // 56 + 88
        "hud_assist_full_nomap.png" | "hud_assist_long_urgent.png" => Some(176.0), // 56 + 120
        "hud_assist_full_map.png" => Some(252.0), // 56 + 196
        _ => None,
    };
    let h = match crop_logical {
        Some(logical) => (w as f32 * logical / 210.0).round() as usize,
        None => h,
    };
    let mut rgb = Vec::with_capacity(w * h * 3);
    for px in &buffer[..w * h] {
        rgb.push(px.r);
        rgb.push(px.g);
        rgb.push(px.b);
    }
    image::save_buffer(path, &rgb, w as u32, h as u32, image::ColorType::Rgb8)
        .expect("save preview png");
    println!("wrote {path} ({w}x{h})");
}

fn main() {
    let scale = std::env::var("RULER_PREVIEW_SCALE")
        .ok()
        .and_then(|s| s.parse::<f32>().ok())
        .unwrap_or(2.5)
        .clamp(0.75, 5.0);
    let last: Rc<RefCell<Option<Rc<MinimalSoftwareWindow>>>> = Rc::new(RefCell::new(None));
    slint::platform::set_platform(Box::new(PreviewPlatform { last: last.clone() })).unwrap();
    fonts::register_bundled_fonts();

    // ----- HUD -----
    let hud = Hud::new().unwrap();
    let hud_window = last.borrow_mut().take().expect("hud window");
    let hw = (210.0 * scale).round() as usize;
    let hh = (82.0 * scale).round() as usize;
    hud_window
        .window()
        .try_dispatch_event(WindowEvent::ScaleFactorChanged {
            scale_factor: scale,
        })
        .unwrap();
    hud_window.set_size(PhysicalSize::new(hw as u32, hh as u32));
    let sky = galaxy::Galaxy::load(
        &std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../icons/timer-galaxy.png"),
    );
    hud.set_galaxy(sky.panel(hw as u32, (56.0 * scale).round() as u32));
    hud.show().unwrap();

    hud.set_mode(HudMode::Idle);
    hud.set_message("等待进入战斗".into());
    render_png(&hud_window, hw, hh, "hud_waiting.png");

    hud.set_mode(HudMode::Running);
    hud.set_time_str("01:23:45".into());
    hud.set_frame_str("17".into());
    hud.set_total_str("/30".into());
    render_png(&hud_window, hw, hh, "hud_running.png");

    hud.set_frame_str("120".into());
    hud.set_total_str("/120".into());
    hud.set_lap_str("48".into());
    hud.set_cost_negative(false);
    hud.set_update_available(true);
    hud.set_update_text("更新".into());
    render_png(&hud_window, hw, hh, "hud_max.png");

    hud.set_force_controls(true);
    render_png(&hud_window, hw, hh, "hud_controls.png");

    // ----- optional assist-block scenarios -----
    // Pure timing is already covered by hud_running.png / hud_controls.png.
    // Set RULER_PREVIEW_ASSIST=all (or a comma list of
    // hint,full-map,full-nomap,long) to render the assist states below.
    // Must match ASSIST_H_* / LOGICAL_H in src/overlay/platform/mod.rs.
    const BASE_LOGICAL_H: f32 = 82.0;
    const HINT_LOGICAL_H: f32 = 88.0;
    const FULL_LOGICAL_H: f32 = 120.0;
    const FULL_MAP_LOGICAL_H: f32 = 196.0;
    if let Ok(selection) = std::env::var("RULER_PREVIEW_ASSIST") {
        let pick = |name: &str| {
            selection == "all" || selection.split(',').any(|part| part.trim() == name)
        };
        hud.set_force_controls(false);

        let render_assist =
            |hud_window: &Rc<MinimalSoftwareWindow>, logical_h: f32, file: &str| {
                let ph = (logical_h * scale).round() as usize;
                hud_window.set_size(PhysicalSize::new(hw as u32, ph as u32));
                render_png(hud_window, hw, ph, file);
            };

        if pick("hint") {
            hud.set_assist_visible(true);
            hud.set_assist_mode(1);
            hud.set_assist_urgent(false);
            hud.set_assist_status("记录中 · 等待操作".into());
            hud.set_assist_cue("2.3 秒  01:25:24  重装  部署".into());
            hud.set_assist_detail("".into());
            hud.set_assist_tail("接着 01:32:00 医疗 开启技能".into());
            hud.set_assist_map_ready(false);
            render_assist(&hud_window, BASE_LOGICAL_H + HINT_LOGICAL_H, "hud_assist_hint.png");
        }

        if pick("full-map") {
            hud.set_assist_visible(true);
            hud.set_assist_mode(2);
            hud.set_assist_urgent(false);
            hud.set_assist_status("记录中 · 2.3 秒".into());
            hud.set_assist_cue("2.3 秒  01:25:24  重装  部署".into());
            hud.set_assist_detail("D5 · 朝右".into());
            hud.set_assist_tail("接着 01:32:00 医疗 开启技能".into());
            hud.set_assist_map(load_map_preview());
            hud.set_assist_map_ready(true);
            render_assist(
                &hud_window,
                BASE_LOGICAL_H + FULL_MAP_LOGICAL_H,
                "hud_assist_full_map.png",
            );
        }

        if pick("full-nomap") {
            hud.set_assist_visible(true);
            hud.set_assist_mode(2);
            hud.set_assist_urgent(false);
            hud.set_assist_status("记录中 · 等待操作".into());
            hud.set_assist_cue("2.3 秒  01:25:24  重装  部署".into());
            hud.set_assist_detail("D5 · 朝右".into());
            hud.set_assist_tail("接着 01:32:00 医疗 开启技能".into());
            hud.set_assist_map_ready(false);
            render_assist(
                &hud_window,
                BASE_LOGICAL_H + FULL_LOGICAL_H,
                "hud_assist_full_nomap.png",
            );
        }

        if pick("long") {
            hud.set_assist_visible(true);
            hud.set_assist_mode(2);
            hud.set_assist_urgent(true);
            hud.set_assist_status("记录中 · 紧急提示".into());
            hud.set_assist_cue(
                "紧急：敌方重装单位正在突破蓝门，请立即在关键路口部署重装干员并开启技能阻挡".into(),
            );
            hud.set_assist_detail("D5 · 朝右 · 冷却 3.2s".into());
            hud.set_assist_tail(
                "这是超长次提示，用于检查单行省略：剩余费用 99，可部署位 4，建议优先清理高台术师，随后补上医疗与输出。"
                    .into(),
            );
            hud.set_assist_map_ready(false);
            render_assist(
                &hud_window,
                BASE_LOGICAL_H + FULL_LOGICAL_H,
                "hud_assist_long_urgent.png",
            );
        }

        // Restore collapsed pure-timer state for any later renders.
        hud.set_assist_visible(false);
        hud.set_assist_mode(0);
        hud.set_assist_map_ready(false);
        hud_window.set_size(PhysicalSize::new(hw as u32, hh as u32));
    }

    if std::env::var_os("RULER_PREVIEW_HUD_ONLY").is_some() {
        return;
    }

    // ----- Menu -----
    let menu = RulerMenu::new().unwrap();
    let menu_window = last.borrow_mut().take().expect("menu window");

    let profile_rows = vec![
        ProfileRow {
            name: "1-7 三星".into(),
            frames: "29".into(),
            active: true,
        },
        ProfileRow {
            name: "CE-5 速通".into(),
            frames: "30".into(),
            active: false,
        },
    ];
    let n = profile_rows.len();
    menu.set_profiles(ModelRc::new(VecModel::from(profile_rows)));
    menu.set_display_mode(0);
    menu.set_scale_index(1);
    menu.set_timer_enabled(true);
    let source = match std::env::var("RULER_PREVIEW_LOCALE").as_deref() {
        Ok("en_US") => include_str!("../../../ruler/locales/en_US.json"),
        _ => include_str!("../../../ruler/locales/zh_CN.json"),
    };
    let labels: std::collections::HashMap<String, String> = serde_json::from_str(source).unwrap();
    let label = |key: &str| slint::SharedString::from(labels[key].as_str());
    menu.set_cap_calibration(label("overlay.menu.calibration"));
    menu.set_cap_display(label("overlay.menu.display"));
    menu.set_cap_scale(label("overlay.menu.scale"));
    menu.set_cap_timer(label("overlay.menu.timer"));
    menu.set_cap_cancel(label("overlay.dialog.cancel"));
    menu.set_cap_delete(label("overlay.dialog.delete.confirm"));
    menu.set_label_new(label("overlay.menu.new_short"));
    menu.set_about_text(label("overlay.menu.about"));
    menu.set_cap_upstream(label("overlay.menu.upstream"));
    menu.set_update_available(false);
    menu.set_update_text(label("update.badge.menu"));

    let menu_w_logical = menu.get_menu_width();
    let menu_h_logical = 190.0 + 30.0 * n as f32;
    let mw = (menu_w_logical * scale).round() as usize;
    let mh = (menu_h_logical * scale).round() as usize;
    menu_window
        .window()
        .try_dispatch_event(WindowEvent::ScaleFactorChanged {
            scale_factor: scale,
        })
        .unwrap();
    menu_window.set_size(PhysicalSize::new(mw as u32, mh as u32));
    menu.show().unwrap();
    // Activate so the inline-rename TextInput can take focus + show its caret.
    let _ = menu_window
        .window()
        .try_dispatch_event(WindowEvent::WindowActiveChanged(true));
    render_png(&menu_window, mw, mh, "hud_menu.png");
    menu.set_display_mode(1);
    render_png(&menu_window, mw, mh, "hud_menu_zero.png");
    menu.set_display_mode(2);
    render_png(&menu_window, mw, mh, "hud_menu_one.png");
    menu.set_display_mode(0);
    if std::env::var_os("RULER_PREVIEW_MODES_ONLY").is_some() {
        return;
    }
    menu.set_update_available(true);
    render_png(&menu_window, mw, mh, "hud_menu_update.png");
    menu.set_update_available(false);

    // inline rename state on row 0
    menu.set_deleting_index(-1);
    menu.set_editing_index(0);
    render_png(&menu_window, mw, mh, "hud_menu_rename.png");

    // inline delete-confirm state on row 1
    menu.set_editing_index(-1);
    menu.set_deleting_index(1);
    render_png(&menu_window, mw, mh, "hud_menu_delete.png");

    // ----- Wizard -----
    let wizard = Wizard::new().unwrap();
    let wizard_window = last.borrow_mut().take().expect("wizard window");

    let rows = vec![
        TargetRow {
            name: "MuMu #0".into(),
            detail: "127.0.0.1:16384 | D:\\MuMuPlayer-12.0".into(),
            latency: "12.3 ms".into(),
            latency_class: 1,
            error: false,
            selected: true,
        },
        TargetRow {
            name: "LDPlayer #0".into(),
            detail: "emulator-5554 | D:\\LDPlayer9".into(),
            latency: "45.0 ms".into(),
            latency_class: 3,
            error: false,
            selected: false,
        },
        TargetRow {
            name: "Windows 明日方舟".into(),
            detail: "明日方舟 [UnityWndClass]".into(),
            latency: "connect failed: device offline".into(),
            latency_class: 5,
            error: true,
            selected: false,
        },
    ];
    wizard.set_rows(ModelRc::new(VecModel::from(rows)));
    wizard.set_title_text("首次使用配置向导".into());
    wizard.set_header_text("请选择当前可用的明日方舟目标。当前平均截图延迟: 12.3 ms".into());
    wizard.set_status_text("已选择: MuMu #0\n平均截图延迟: 12.3 ms".into());
    wizard.set_status_error(false);
    wizard.set_cap_preview("实时截图预览".into());
    wizard.set_cap_empty("正在扫描目标并测量截图延迟...".into());
    wizard.set_cap_auto("下次自动选择该实例".into());
    wizard.set_cap_refresh("刷新".into());
    wizard.set_cap_start("保存并启动".into());
    wizard.set_cap_cancel("取消".into());
    wizard.set_preview_placeholder("预览不可用".into());
    wizard.set_cap_telemetry("发送匿名统计数据".into());
    wizard.set_cap_telemetry_hint("为了满足我的好奇心，也方便后续开发。".into());
    wizard.set_cap_debug_show("显示调试选项".into());
    wizard.set_cap_debug_hide("隐藏调试选项".into());
    wizard.set_update_available(true);
    wizard.set_update_text("新版本 v2.3.0".into());
    wizard.set_auto_checked(true);
    wizard.set_telemetry_checked(true);
    wizard.set_has_preview(true);
    wizard.set_preview(synthetic_preview(160, 90));

    let ww = (560.0 * scale).round() as usize;
    let wh = (443.0 * scale).round() as usize;
    wizard_window
        .window()
        .try_dispatch_event(WindowEvent::ScaleFactorChanged {
            scale_factor: scale,
        })
        .unwrap();
    wizard_window.set_size(PhysicalSize::new(ww as u32, wh as u32));
    wizard.show().unwrap();
    let _ = wizard_window
        .window()
        .try_dispatch_event(WindowEvent::WindowActiveChanged(true));
    render_png(&wizard_window, ww, wh, "wizard.png");
}

/// 160x90 RGBA map preview: optional raw RGBA file via
/// `RULER_PREVIEW_MAP_RGBA=<path>`, otherwise the synthetic placeholder.
fn load_map_preview() -> slint::Image {
    if let Ok(path) = std::env::var("RULER_PREVIEW_MAP_RGBA") {
        if let Ok(bytes) = std::fs::read(&path) {
            if bytes.len() == 160 * 90 * 4 {
                let mut buffer = slint::SharedPixelBuffer::<slint::Rgba8Pixel>::new(160, 90);
                buffer.make_mut_bytes().copy_from_slice(&bytes);
                return slint::Image::from_rgba8(buffer);
            }
            eprintln!(
                "RULER_PREVIEW_MAP_RGBA ignored: expected 160x90 RGBA ({} bytes)",
                bytes.len()
            );
        }
    }
    synthetic_preview(160, 90)
}

/// A small synthetic RGBA gradient standing in for a live capture preview.
fn synthetic_preview(w: u32, h: u32) -> slint::Image {
    let mut buffer = slint::SharedPixelBuffer::<slint::Rgba8Pixel>::new(w, h);
    let bytes = buffer.make_mut_bytes();
    for y in 0..h as usize {
        for x in 0..w as usize {
            let i = (y * w as usize + x) * 4;
            bytes[i] = (x * 255 / w as usize) as u8;
            bytes[i + 1] = (y * 255 / h as usize) as u8;
            bytes[i + 2] = 140;
            bytes[i + 3] = 255;
        }
    }
    slint::Image::from_rgba8(buffer)
}
