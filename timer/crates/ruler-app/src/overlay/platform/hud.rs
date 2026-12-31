//! The HUD overlay window: a layered, top-most, click-through-where-empty
//! window that software-renders `hud.slint`, owns the message loop and the
//! 16 ms repaint timer, mirrors `SharedAppState` into HUD properties, and
//! handles pointer drag / tray plumbing. Its right-click opens the [`super::menu`].

use std::{
    cell::Cell,
    rc::Rc,
    sync::{
        atomic::{AtomicIsize, Ordering},
        mpsc::Sender,
        Arc,
    },
    time::Instant,
};

use slint::{
    platform::{
        software_renderer::{MinimalSoftwareWindow, SoftwareRenderer},
        PointerEventButton, WindowAdapter, WindowEvent,
    },
    ComponentHandle, LogicalPosition, PhysicalSize,
};

use super::geometry::{
    advance_displayed_progress, assist_logical_height, compute_reset_phase, initial_geometry,
    outer_area_should_pass_through_at, placed_origin, total_logical_height,
};
use super::{menu, LOGICAL_PANEL_H, LOGICAL_W, OVERLAY_TIMER_INTERVAL_MS};
use crate::overlay::OverlayError;
use crate::{
    commands::UiCommand,
    i18n::I18n,
    icons::IconSet,
    slint_win::{create_dib, ensure_platform, logical_pos, wide, PreBgra, WindowSlot},
    tray,
    ui::{Hud, HudMode},
    ui_state::{OverlayMode, ResetKind},
    worker::SharedAppState,
};
use windows::{
    core::PCWSTR,
    Win32::{
        Foundation::{HINSTANCE, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM},
        Graphics::Gdi::{
            BitBlt, CreateRectRgn, DeleteDC, DeleteObject, GetMonitorInfoW, InvalidateRect,
            MonitorFromWindow, SetWindowRgn, HBITMAP, HDC, HGDIOBJ, MONITORINFO,
            MONITOR_DEFAULTTONEAREST, SRCCOPY,
        },
        System::LibraryLoader::GetModuleHandleW,
        UI::{
            Controls::WM_MOUSELEAVE,
            Input::KeyboardAndMouse::{
                ReleaseCapture, SetCapture, TrackMouseEvent, TME_LEAVE, TRACKMOUSEEVENT,
            },
            Shell::NOTIFYICONDATAW,
            WindowsAndMessaging::{
                CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GetCursorPos,
                GetMessageW, GetSystemMetrics, GetWindowLongPtrW, GetWindowRect, LoadCursorW,
                PostMessageW, PostQuitMessage, RegisterClassW, SetTimer, SetWindowLongPtrW,
                SetWindowPos, ShowWindow, SystemParametersInfoW, TranslateMessage, CREATESTRUCTW,
                CS_HREDRAW, CS_VREDRAW, GWLP_USERDATA, HICON, HMENU, IDC_ARROW, MSG, SM_CXSCREEN,
                SM_CYSCREEN, SPI_GETWORKAREA, SWP_NOACTIVATE, SWP_NOSIZE, SWP_NOZORDER,
                SW_SHOW, SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS, WINDOW_EX_STYLE, WINDOW_STYLE, WM_APP,
                WM_DESTROY, WM_LBUTTONDOWN, WM_LBUTTONUP, WM_MOUSEMOVE, WM_NCCREATE, WM_NCHITTEST,
                WM_PAINT, WM_RBUTTONUP, WM_TIMER, WNDCLASSW, WS_EX_APPWINDOW, WS_EX_TOPMOST,
                WS_POPUP, WS_VISIBLE,
            },
        },
    },
};

const OVERLAY_TIMER_ID: usize = 1;
const WM_OVERLAY_WAKE: u32 = WM_APP + 2;
const WM_TRAYICON: u32 = WM_APP + 1;
const HTTRANSPARENT_RESULT: isize = -1;

/// In-flight reset cover animation. `kind` selects the label text.
#[derive(Clone, Copy)]
struct ResetAnim {
    start: Instant,
    kind: ResetKind,
}

pub(super) struct WindowState {
    hud: Hud,
    icons: Arc<IconSet>,
    window: Rc<MinimalSoftwareWindow>,
    pub(super) state: Arc<SharedAppState>,
    pub(super) command_tx: Sender<UiCommand>,
    pub(super) i18n: Arc<I18n>,
    // software framebuffer backed by a DIB section (no copy on present)
    mem_dc: HDC,
    dib: HBITMAP,
    bits: *mut PreBgra,
    buf_w: usize,
    buf_h: usize,
    clip: (i32, i32),
    pub(super) scale: f32,
    base_scale: f32,
    scale_mult: f32,
    displayed_progress: f32,
    last_mode: OverlayMode,
    // Reset cover animation: detects new resets via `reset_pulse` and plays
    // the cover sweep. `None` when idle.
    reset_anim: Option<ResetAnim>,
    last_reset_pulse: u32,
    // factory slot, used to claim windows for menu/dialog popups
    pub(super) window_slot: WindowSlot,
    // tray icon bound to this window (Shell_NotifyIcon)
    nid: NOTIFYICONDATAW,
    tray_icon: Option<HICON>,
    // guards against a re-entrant popup (e.g. tray click while menu is open)
    pub(super) menu_open: bool,
    // pointer / drag bookkeeping
    mouse_down: bool,
    moved: bool,
    drag_on_bg: Rc<Cell<bool>>,
    drag_origin: POINT,
    window_origin: POINT,
    tracking_leave: bool,
    // Assist block layout (logical height currently applied to the window;
    // 0 = collapsed pure timer). The panel-home origin is what collapsing
    // returns to; expanding derives the window top from it without drift.
    assist_h: f32,
    anchor_left: i32,
    anchor_top: i32,
    // Map thumbnail cache: converted only when `map_id` changes.
    map_cache_id: u64,
    map_cache: Option<slint::Image>,
}

impl Drop for WindowState {
    fn drop(&mut self) {
        unsafe {
            let _ = DeleteDC(self.mem_dc);
            let _ = DeleteObject(HGDIOBJ(self.dib.0));
        }
    }
}

pub(crate) fn run(
    shared_state: Arc<SharedAppState>,
    command_tx: Sender<UiCommand>,
    i18n: Arc<I18n>,
    icons: Arc<IconSet>,
    placement: crate::overlay::OverlayPlacement,
) -> Result<(), OverlayError> {
    // Shared, idempotent platform init: the config wizard may have already
    // installed it (set_platform is once-per-process). NewBuffer repaint and
    // bundled fonts are configured there.
    let slot: WindowSlot = ensure_platform();

    let hud = Hud::new()
        .map_err(|error| OverlayError::new(format!("failed to build HUD component: {error}")))?;
    let window = slot
        .borrow_mut()
        .take()
        .ok_or_else(|| OverlayError::new("platform did not produce a HUD window"))?;

    let scale_mult = placement.scale_or_default();
    let (left, top, width, height, base_scale) = initial_geometry(placement.pos, scale_mult);
    let scale = base_scale * scale_mult;

    // Drive layout at the fixed logical design size via the scale factor.
    window
        .window()
        .try_dispatch_event(WindowEvent::ScaleFactorChanged {
            scale_factor: scale,
        })
        .map_err(|error| OverlayError::new(format!("scale dispatch failed: {error}")))?;
    window.set_size(PhysicalSize::new(width as u32, height as u32));
    hud.set_galaxy(
        icons.galaxy.panel(width as u32, (LOGICAL_PANEL_H * scale).round() as u32),
    );

    let drag_on_bg = Rc::new(Cell::new(false));
    let hwnd_cell = Rc::new(Cell::new(0isize));
    wire_callbacks(&hud, &shared_state, &command_tx, &drag_on_bg, &hwnd_cell);

    hud.show()
        .map_err(|error| OverlayError::new(format!("failed to show HUD: {error}")))?;

    unsafe {
        let instance = GetModuleHandleW(PCWSTR::null())
            .map_err(|error| OverlayError::new(format!("GetModuleHandleW failed: {error}")))?;
        let class_name = wide("RulerOverlayWindowClass");
        let title = wide("明日方舟费用尺 - OBS");

        let class = WNDCLASSW {
            style: CS_HREDRAW | CS_VREDRAW,
            lpfnWndProc: Some(window_proc),
            hInstance: HINSTANCE(instance.0),
            lpszClassName: PCWSTR(class_name.as_ptr()),
            hCursor: LoadCursorW(HINSTANCE::default(), IDC_ARROW)
                .map_err(|error| OverlayError::new(format!("LoadCursorW failed: {error}")))?,
            ..Default::default()
        };
        let atom = RegisterClassW(&class);
        if atom == 0 {
            return Err(OverlayError::new("RegisterClassW failed"));
        }

        let (mem_dc, dib, bits) = create_dib(width, height)
            .ok_or_else(|| OverlayError::new("failed to create framebuffer DIB"))?;

        let window_state = Box::new(WindowState {
            hud,
            icons: Arc::clone(&icons),
            window: window.clone(),
            state: Arc::clone(&shared_state),
            command_tx,
            i18n,
            mem_dc,
            dib,
            bits,
            buf_w: width as usize,
            buf_h: height as usize,
            clip: (0, 0),
            scale,
            base_scale,
            scale_mult,
            displayed_progress: 0.0,
            last_mode: OverlayMode::Booting,
            reset_anim: None,
            last_reset_pulse: 0,
            window_slot: Rc::clone(&slot),
            nid: NOTIFYICONDATAW::default(),
            tray_icon: None,
            menu_open: false,
            mouse_down: false,
            moved: false,
            drag_on_bg,
            drag_origin: POINT::default(),
            window_origin: POINT::default(),
            tracking_leave: false,
            assist_h: 0.0,
            anchor_left: left,
            anchor_top: top,
            map_cache_id: 0,
            map_cache: None,
        });
        let state_ptr = Box::into_raw(window_state);

        let hwnd = CreateWindowExW(
            WINDOW_EX_STYLE(WS_EX_TOPMOST.0 | WS_EX_APPWINDOW.0),
            PCWSTR(class_name.as_ptr()),
            PCWSTR(title.as_ptr()),
            WINDOW_STYLE(WS_POPUP.0 | WS_VISIBLE.0),
            left,
            top,
            width,
            height,
            HWND::default(),
            HMENU::default(),
            HINSTANCE(instance.0),
            Some(state_ptr.cast()),
        )
        .map_err(|error| OverlayError::new(format!("CreateWindowExW failed: {error}")))?;

        if hwnd.0.is_null() {
            let _ = Box::from_raw(state_ptr);
            return Err(OverlayError::new("CreateWindowExW returned null"));
        }
        hwnd_cell.set(hwnd.0 as isize);

        let overlay_hwnd = Arc::new(AtomicIsize::new(hwnd.0 as isize));
        let overlay_waker_hwnd = Arc::clone(&overlay_hwnd);
        shared_state.set_overlay_waker(Some(Arc::new(move || {
            let raw_hwnd = overlay_waker_hwnd.load(Ordering::Relaxed);
            if raw_hwnd != 0 {
                let _ = PostMessageW(
                    HWND(raw_hwnd as *mut _),
                    WM_OVERLAY_WAKE,
                    WPARAM(0),
                    LPARAM(0),
                );
            }
        })));

        let _ = ShowWindow(hwnd, SW_SHOW);
        let _ = SetTimer(hwnd, OVERLAY_TIMER_ID, OVERLAY_TIMER_INTERVAL_MS, None);
        let _ = PostMessageW(hwnd, WM_OVERLAY_WAKE, WPARAM(0), LPARAM(0));

        // Tray icon now lives on the UI thread alongside the HUD, so its
        // right-click can open the same Slint menu.
        if let Some((nid, tray_icon)) = tray::win32::install(hwnd, &icons, WM_TRAYICON) {
            if let Some(state) = window_state_mut(hwnd) {
                state.nid = nid;
                state.tray_icon = tray_icon;
            }
        }

        let mut message = MSG::default();
        loop {
            let result = GetMessageW(&mut message, HWND::default(), 0, 0).0;
            if result == -1 {
                return Err(OverlayError::new("GetMessageW failed"));
            }
            if result == 0 {
                break;
            }
            let _ = TranslateMessage(&message);
            DispatchMessageW(&message);
        }

        overlay_hwnd.store(0, Ordering::Relaxed);
        shared_state.set_overlay_waker(None);
        Ok(())
    }
}

fn wire_callbacks(
    hud: &Hud,
    state: &Arc<SharedAppState>,
    command_tx: &Sender<UiCommand>,
    drag_on_bg: &Rc<Cell<bool>>,
    _hwnd_cell: &Rc<Cell<isize>>,
) {
    hud.on_start_clicked({
        let tx = command_tx.clone();
        move || {
            let _ = tx.send(UiCommand::StartCalibration);
        }
    });
    hud.on_reset_clicked({
        let tx = command_tx.clone();
        move || {
            let _ = tx.send(UiCommand::ResetTimer);
        }
    });
    hud.on_undo_reset_clicked({
        let tx = command_tx.clone();
        move || {
            let _ = tx.send(UiCommand::UndoResetTimer);
        }
    });
    hud.on_lap_clicked({
        let tx = command_tx.clone();
        move || {
            let _ = tx.send(UiCommand::ToggleLapTimer);
        }
    });
    hud.on_back_cycle({
        let tx = command_tx.clone();
        let state = Arc::clone(state);
        move || {
            let frames = state.snapshot().ui.total_frames_in_cycle;
            let _ = tx.send(UiCommand::AdjustTimer { frames: -frames });
        }
    });
    hud.on_fwd_cycle({
        let tx = command_tx.clone();
        let state = Arc::clone(state);
        move || {
            let frames = state.snapshot().ui.total_frames_in_cycle;
            let _ = tx.send(UiCommand::AdjustTimer { frames });
        }
    });
    hud.on_open_update(crate::bridge::show);
    hud.on_expand_clicked(crate::bridge::show);
    hud.on_bg_pressed({
        let drag_on_bg = Rc::clone(drag_on_bg);
        move || drag_on_bg.set(true)
    });
    hud.on_bg_released({
        let drag_on_bg = Rc::clone(drag_on_bg);
        move || drag_on_bg.set(false)
    });
}

unsafe extern "system" fn window_proc(
    hwnd: HWND,
    message: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    match message {
        WM_NCCREATE => {
            let create_struct = lparam.0 as *const CREATESTRUCTW;
            let state_ptr = (*create_struct).lpCreateParams as *mut WindowState;
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, state_ptr as isize);
            // Let Windows store the stable caption for capture source matching.
            DefWindowProcW(hwnd, message, wparam, lparam)
        }
        WM_PAINT => {
            // Keep a real redirected client surface for OBS BitBlt and WGC.
            // Never read from a desktop DC or the window underneath the HUD.
            let mut paint = windows::Win32::Graphics::Gdi::PAINTSTRUCT::default();
            let hdc = windows::Win32::Graphics::Gdi::BeginPaint(hwnd, &mut paint);
            if let Some(s) = window_state_mut(hwnd) {
                let _ = BitBlt(
                    hdc,
                    0,
                    0,
                    s.buf_w as i32,
                    s.buf_h as i32,
                    s.mem_dc,
                    0,
                    0,
                    SRCCOPY,
                );
            }
            let _ = windows::Win32::Graphics::Gdi::EndPaint(hwnd, &paint);
            LRESULT(0)
        }
        WM_NCHITTEST => {
            if let Some(state) = window_state_mut(hwnd) {
                if outer_area_should_pass_through(hwnd, state) {
                    return LRESULT(HTTRANSPARENT_RESULT);
                }
            }
            DefWindowProcW(hwnd, message, wparam, lparam)
        }
        WM_TIMER => {
            if should_exit(hwnd) {
                let _ = DestroyWindow(hwnd);
            } else {
                tick(hwnd);
            }
            LRESULT(0)
        }
        WM_OVERLAY_WAKE => {
            // Worker notifications can arrive at ~1 kHz; rendering is
            // throttled to the 16 ms timer, so only act on a prompt exit.
            if should_exit(hwnd) {
                let _ = DestroyWindow(hwnd);
            }
            LRESULT(0)
        }
        WM_LBUTTONDOWN => {
            handle_left_down(hwnd, lparam);
            LRESULT(0)
        }
        WM_MOUSEMOVE => {
            handle_mouse_move(hwnd, lparam);
            LRESULT(0)
        }
        WM_MOUSELEAVE => {
            if let Some(state) = window_state_mut(hwnd) {
                state.tracking_leave = false;
                let _ = state
                    .window
                    .window()
                    .try_dispatch_event(WindowEvent::PointerExited);
            }
            LRESULT(0)
        }
        WM_LBUTTONUP => {
            handle_left_up(hwnd);
            LRESULT(0)
        }
        WM_RBUTTONUP => {
            menu::show_menu(hwnd);
            LRESULT(0)
        }
        WM_TRAYICON => {
            // Shell forwards the mouse action in the low word of lparam.
            if lparam.0 as u32 == WM_LBUTTONUP {
                crate::bridge::show();
            }
            if lparam.0 as u32 == WM_RBUTTONUP {
                if let Some(state) = window_state_mut(hwnd) {
                    let snapshot = state.state.snapshot();
                    let tip = match snapshot.ui.mode {
                        OverlayMode::Running => "明日方舟费用条尺子".to_string(),
                        _ => snapshot.ui.message.clone(),
                    };
                    tray::win32::update_tooltip(&mut state.nid, &tip);
                }
                menu::show_menu(hwnd);
            }
            LRESULT(0)
        }
        WM_DESTROY => {
            let state_ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *mut WindowState;
            if !state_ptr.is_null() {
                (*state_ptr).state.set_overlay_waker(None);
                tray::win32::remove(&(*state_ptr).nid, (*state_ptr).tray_icon);
                let _ = Box::from_raw(state_ptr);
                SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
            }
            PostQuitMessage(0);
            LRESULT(0)
        }
        _ => DefWindowProcW(hwnd, message, wparam, lparam),
    }
}

unsafe fn tick(hwnd: HWND) {
    slint::platform::update_timers_and_animations();
    let Some(state) = window_state_mut(hwnd) else {
        return;
    };
    let snapshot = state.state.snapshot();
    let assist = crate::bridge::assist();

    let want_mult = f32::from(snapshot.ui.overlay_scale_pct) / 100.0;
    if (want_mult - state.scale_mult).abs() > 0.001 {
        apply_scale(hwnd, state, want_mult);
    }

    sync_properties(state, &snapshot.ui, assist.as_deref());
    let want_assist_h = desired_assist_height(assist.as_deref());
    if (want_assist_h - state.assist_h).abs() > 0.001 {
        resize_for_layout(hwnd, state, want_assist_h);
    }
    advance_reset_anim(state, &snapshot.ui);

    let w = state.buf_w;
    let h = state.buf_h;
    let bits = state.bits;
    let drawn = state.window.draw_if_needed(|renderer: &SoftwareRenderer| {
        let buffer = unsafe { std::slice::from_raw_parts_mut(bits, w * h) };
        renderer.render(buffer, w);
    });
    let controls = state.tracking_leave && matches!(snapshot.ui.mode, OverlayMode::Running);
    // Region always covers the panel plus the assist block when shown; the
    // hover toolbar band is added only while controls are revealed.
    let content_h = ((LOGICAL_PANEL_H + state.assist_h) * state.scale).round() as i32;
    let clip = (
        w as i32,
        if controls { h as i32 } else { content_h },
    );
    if state.clip != clip {
        state.clip = clip;
        let region = CreateRectRgn(0, 0, clip.0, clip.1);
        if SetWindowRgn(hwnd, region, true) == 0 {
            let _ = DeleteObject(HGDIOBJ(region.0));
        }
    }
    if drawn {
        let _ = InvalidateRect(hwnd, None, false);
        state
            .state
            .record_overlay_paint(snapshot.worker_timing.sample_index, Instant::now());
    }
}

/// Work area `(left, top, right, bottom)` of the monitor the HUD currently
/// lives on (supports negative-coordinate secondary monitors). Falls back to
/// the primary work area, then to the primary screen bounds.
fn work_area(hwnd: HWND) -> (i32, i32, i32, i32) {
    unsafe {
        let monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if !monitor.0.is_null() {
            let mut info = MONITORINFO {
                cbSize: std::mem::size_of::<MONITORINFO>() as u32,
                ..Default::default()
            };
            if GetMonitorInfoW(monitor, &mut info).as_bool() {
                let rect = info.rcWork;
                if rect.right > rect.left && rect.bottom > rect.top {
                    return (rect.left, rect.top, rect.right, rect.bottom);
                }
            }
        }
        let mut rect = RECT::default();
        let ok = SystemParametersInfoW(
            SPI_GETWORKAREA,
            0,
            Some(&mut rect as *mut RECT as *mut _),
            SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS(0),
        )
        .is_ok();
        if ok && rect.right > rect.left && rect.bottom > rect.top {
            return (rect.left, rect.top, rect.right, rect.bottom);
        }
        (
            0,
            0,
            GetSystemMetrics(SM_CXSCREEN),
            GetSystemMetrics(SM_CYSCREEN),
        )
    }
}

/// Replace the framebuffer DIB + window surface at `want_w x want_h`.
/// The new DIB is allocated first and the old resources are only released
/// once allocation succeeds; on failure the previous surface is kept intact.
/// Repositions the window from the panel-home anchor so height changes stay
/// inside the work area and collapsing returns to the home position.
unsafe fn commit_surface(
    hwnd: HWND,
    state: &mut WindowState,
    want_w: i32,
    want_h: i32,
    new_scale: Option<f32>,
) -> bool {
    if want_w <= 0 || want_h <= 0 {
        return false;
    }
    let Some((mem_dc, dib, bits)) = create_dib(want_w, want_h) else {
        return false;
    };

    let old_dc = state.mem_dc;
    let old_dib = state.dib;
    state.mem_dc = mem_dc;
    state.dib = dib;
    state.bits = bits;
    state.buf_w = want_w as usize;
    state.buf_h = want_h as usize;
    let _ = DeleteDC(old_dc);
    let _ = DeleteObject(HGDIOBJ(old_dib.0));

    if let Some(effective) = new_scale {
        state.scale = effective;
        state.hud.set_galaxy(state.icons.galaxy.panel(
            want_w as u32,
            (LOGICAL_PANEL_H * effective).round() as u32,
        ));
        let _ = state
            .window
            .window()
            .try_dispatch_event(WindowEvent::ScaleFactorChanged {
                scale_factor: effective,
            });
    }
    state
        .window
        .set_size(PhysicalSize::new(want_w as u32, want_h as u32));

    let (left, top) = placed_origin(
        state.anchor_left,
        state.anchor_top,
        want_w,
        want_h,
        work_area(hwnd),
    );
    let _ = SetWindowPos(
        hwnd,
        HWND::default(),
        left,
        top,
        want_w,
        want_h,
        SWP_NOZORDER | SWP_NOACTIVATE,
    );
    true
}

unsafe fn apply_scale(hwnd: HWND, state: &mut WindowState, new_mult: f32) {
    let effective = state.base_scale * new_mult;
    let want_w = (LOGICAL_W * effective).round() as i32;
    let want_h = (total_logical_height(state.assist_h) * effective).round() as i32;
    if commit_surface(hwnd, state, want_w, want_h, Some(effective)) {
        state.scale_mult = new_mult;
    }
}

/// Show/hide or resize the assist block. Keeps the previous surface if the
/// new DIB cannot be allocated and retries on the next tick.
unsafe fn resize_for_layout(hwnd: HWND, state: &mut WindowState, want_assist_h: f32) {
    let want_w = (LOGICAL_W * state.scale).round() as i32;
    let want_h = (total_logical_height(want_assist_h) * state.scale).round() as i32;
    if want_w == state.buf_w as i32 && want_h == state.buf_h as i32 {
        state.assist_h = want_assist_h;
        return;
    }
    if commit_surface(hwnd, state, want_w, want_h, None) {
        state.assist_h = want_assist_h;
    }
}

/// `(visible, mode, map_ok)` from the bridge assist snapshot. A map is only
/// usable when it carries a full 160x90 RGBA frame.
fn assist_view(assist: Option<&crate::bridge::Assist>) -> (bool, u8, bool) {
    match assist {
        Some(a) if a.mode == 1 => (true, 1, false),
        Some(a) if a.mode == 2 => {
            let map_ok = a
                .map
                .as_ref()
                .is_some_and(|map| map.len() == 160 * 90 * 4);
            (true, 2, map_ok)
        }
        _ => (false, 0, false),
    }
}

fn desired_assist_height(assist: Option<&crate::bridge::Assist>) -> f32 {
    let (visible, mode, map_ok) = assist_view(assist);
    if visible {
        assist_logical_height(mode, map_ok)
    } else {
        0.0
    }
}

fn rgba_map_image(data: &[u8]) -> slint::Image {
    let mut buffer = slint::SharedPixelBuffer::<slint::Rgba8Pixel>::new(160, 90);
    let dst = buffer.make_mut_bytes();
    let n = dst.len().min(data.len());
    dst[..n].copy_from_slice(&data[..n]);
    slint::Image::from_rgba8(buffer)
}

fn sync_properties(
    state: &mut WindowState,
    ui: &crate::ui_state::UiSnapshot,
    assist: Option<&crate::bridge::Assist>,
) {
    let displayed_progress = displayed_calibration_progress(state, ui);
    let progress_text = displayed_progress.round().clamp(0.0, 100.0) as u8;

    {
        let hud = &state.hud;

        hud.set_mode(map_mode(&ui.mode));
        hud.set_time_str(ui.time_str.as_str().into());
        hud.set_frame_str(ui.display_frame.as_str().into());
        hud.set_undo_reset_enabled(ui.can_undo_reset);

        let negative = ui.display_total.ends_with('*');
        let total_clean = ui.display_total.trim_end_matches('*');
        hud.set_total_str(total_clean.into());
        hud.set_cost_negative(negative);

        let lap = ui
            .lap_frames
            .map(|frames| frames.to_string())
            .unwrap_or_default();
        hud.set_lap_str(lap.into());

        hud.set_progress(displayed_progress);
        hud.set_progress_str(format!("{progress_text}%").into());

        hud.set_cursor_blocked(ui.cursor_blocked);
        hud.set_cursor_warning_text(state.i18n.tr("overlay.cursor.blocked").into());
        hud.set_update_available(crate::bridge::connected());
        hud.set_update_text(if crate::bridge::enabled() {
            "记录中".into()
        } else {
            "记录".into()
        });

        let message = match ui.mode {
            OverlayMode::Idle => state.i18n.tr("overlay.msg.idle"),
            OverlayMode::PreCalibration => state.i18n.tr("overlay.msg.pre_cal"),
            OverlayMode::Error | OverlayMode::Booting => ui.message.clone(),
            _ => String::new(),
        };
        hud.set_message(message.into());
    }

    // ---- assist block (None => pure timer, all assist properties cleared) ----
    let (visible, mode, map_ok) = assist_view(assist);
    {
        let hud = &state.hud;
        hud.set_assist_visible(visible);
        hud.set_assist_mode(mode as i32);
        if let (true, Some(assist)) = (visible, assist) {
            hud.set_assist_urgent(assist.urgent);
            hud.set_assist_status(assist.status.as_str().into());
            hud.set_assist_cue(assist.cue.as_str().into());
            hud.set_assist_detail(if mode == 2 { assist.detail.as_str() } else { "" }.into());
            hud.set_assist_tail(assist.tail.as_str().into());
        } else {
            hud.set_assist_urgent(false);
            hud.set_assist_status("".into());
            hud.set_assist_cue("".into());
            hud.set_assist_detail("".into());
            hud.set_assist_tail("".into());
        }
    }

    // Map thumbnail: cached by `map_id`; only converted when the id changes.
    // When the map/assist disappears, drop both the cache and the Slint image
    // so no stale frame can linger after a disconnect.
    let mut map_ready = false;
    if visible && mode == 2 && map_ok {
        if let Some(assist) = assist {
            if let Some(map) = assist.map.as_ref() {
                if state.map_cache_id != assist.map_id || state.map_cache.is_none() {
                    let image = rgba_map_image(map.as_slice());
                    state.hud.set_assist_map(image.clone());
                    state.map_cache = Some(image);
                    state.map_cache_id = assist.map_id;
                }
                map_ready = state.map_cache.is_some();
            }
        }
    }
    if !map_ready && (state.map_cache.is_some() || state.map_cache_id != 0) {
        state.map_cache = None;
        state.map_cache_id = 0;
        state.hud.set_assist_map(slint::Image::default());
    }
    state.hud.set_assist_map_ready(map_ready);

    state.last_mode = ui.mode.clone();
}

/// Detect new resets via `reset_pulse` and advance the cover animation.
/// A fresh pulse mid-animation restarts it (overriding the current kind),
/// so a manual reset right after an auto one re-arms cleanly.
fn advance_reset_anim(state: &mut WindowState, ui: &crate::ui_state::UiSnapshot) {
    if ui.reset_pulse != state.last_reset_pulse {
        state.last_reset_pulse = ui.reset_pulse;
        // Always (re)start from the top so the sweep reads as a new event.
        state.reset_anim = Some(ResetAnim {
            start: Instant::now(),
            kind: ui.reset_kind,
        });
    }

    let Some(anim) = state.reset_anim else {
        state.hud.set_reset_active(false);
        return;
    };

    let elapsed = anim.start.elapsed().as_millis();
    let phase = compute_reset_phase(elapsed);
    let hud = &state.hud;
    if phase.done {
        state.reset_anim = None;
        hud.set_reset_active(false);
        return;
    }

    let label_key = match anim.kind {
        ResetKind::Manual => "overlay.reset.manual",
        ResetKind::Auto => "overlay.reset.auto",
    };
    hud.set_reset_active(true);
    hud.set_reset_cover(phase.cover);
    hud.set_reset_top(phase.top);
    hud.set_reset_text(state.i18n.tr(label_key).into());
    hud.set_reset_text_opacity(phase.text_opacity);
}

fn displayed_calibration_progress(
    state: &mut WindowState,
    ui: &crate::ui_state::UiSnapshot,
) -> f32 {
    if ui.mode != OverlayMode::Calibrating {
        state.displayed_progress = 0.0;
        return 0.0;
    }

    let target = ui.progress_percent.clamp(0.0, 100.0);
    if state.last_mode != OverlayMode::Calibrating || target <= 0.0 {
        state.displayed_progress = 0.0;
    }
    if target >= 99.9 {
        state.displayed_progress = 100.0;
        return state.displayed_progress;
    }

    state.displayed_progress = advance_displayed_progress(state.displayed_progress, target);
    state.displayed_progress
}

fn map_mode(mode: &OverlayMode) -> HudMode {
    match mode {
        OverlayMode::Booting => HudMode::Booting,
        OverlayMode::Idle => HudMode::Idle,
        OverlayMode::PreCalibration => HudMode::Precal,
        OverlayMode::Calibrating => HudMode::Calibrating,
        OverlayMode::Running => HudMode::Running,
        OverlayMode::Error => HudMode::Error,
    }
}

unsafe fn handle_left_down(hwnd: HWND, lparam: LPARAM) {
    let Some(state) = window_state_mut(hwnd) else {
        return;
    };
    let mut cursor = POINT::default();
    let _ = GetCursorPos(&mut cursor);
    let mut window_rect = RECT::default();
    let _ = GetWindowRect(hwnd, &mut window_rect);

    state.mouse_down = true;
    state.moved = false;
    state.drag_on_bg.set(false);
    state.drag_origin = cursor;
    state.window_origin = POINT {
        x: window_rect.left,
        y: window_rect.top,
    };
    let _ = SetCapture(hwnd);

    let position = logical_pos(lparam, state.scale);
    let _ = state
        .window
        .window()
        .try_dispatch_event(WindowEvent::PointerPressed {
            position,
            button: PointerEventButton::Left,
        });
}

unsafe fn handle_mouse_move(hwnd: HWND, lparam: LPARAM) {
    let Some(state) = window_state_mut(hwnd) else {
        return;
    };

    if !state.tracking_leave {
        let mut tme = TRACKMOUSEEVENT {
            cbSize: std::mem::size_of::<TRACKMOUSEEVENT>() as u32,
            dwFlags: TME_LEAVE,
            hwndTrack: hwnd,
            dwHoverTime: 0,
        };
        if TrackMouseEvent(&mut tme).is_ok() {
            state.tracking_leave = true;
        }
    }

    if state.mouse_down {
        let mut cursor = POINT::default();
        let _ = GetCursorPos(&mut cursor);
        let dx = cursor.x - state.drag_origin.x;
        let dy = cursor.y - state.drag_origin.y;
        if dx.abs() > 2 || dy.abs() > 2 {
            state.moved = true;
        }
        if state.moved && state.drag_on_bg.get() {
            let _ = SetWindowPos(
                hwnd,
                HWND::default(),
                state.window_origin.x + dx,
                state.window_origin.y + dy,
                0,
                0,
                SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE,
            );
            return;
        }
    }

    let position = logical_pos(lparam, state.scale);
    let _ = state
        .window
        .window()
        .try_dispatch_event(WindowEvent::PointerMoved { position });
}

unsafe fn handle_left_up(hwnd: HWND) {
    let Some(state) = window_state_mut(hwnd) else {
        return;
    };
    let moved = state.moved;
    let dragged_bg = state.drag_on_bg.get();
    state.mouse_down = false;
    state.moved = false;
    state.drag_on_bg.set(false);
    let _ = ReleaseCapture();

    let mut cursor = POINT::default();
    let _ = GetCursorPos(&mut cursor);
    let mut client = cursor;
    let _ = windows::Win32::Graphics::Gdi::ScreenToClient(hwnd, &mut client);
    let position =
        LogicalPosition::new(client.x as f32 / state.scale, client.y as f32 / state.scale);

    if moved && dragged_bg {
        // Drag finished — cancel Slint's press grab so it is not read as a click.
        let _ = state
            .window
            .window()
            .try_dispatch_event(WindowEvent::PointerExited);
        let mut rect = RECT::default();
        if GetWindowRect(hwnd, &mut rect).is_ok() {
            // The panel sits at the window top, so the dragged top is the new
            // panel-home anchor; collapsing returns here.
            state.anchor_left = rect.left;
            state.anchor_top = rect.top;
            let _ = state.command_tx.send(UiCommand::SaveOverlayPlacement {
                x: rect.left,
                y: rect.top,
            });
        }
    } else {
        let _ = state
            .window
            .window()
            .try_dispatch_event(WindowEvent::PointerReleased {
                position,
                button: PointerEventButton::Left,
            });
    }
}

unsafe fn should_exit(hwnd: HWND) -> bool {
    window_state(hwnd)
        .map(|state| state.state.snapshot().ui.should_exit)
        .unwrap_or(false)
}

pub(super) unsafe fn window_state<'a>(hwnd: HWND) -> Option<&'a WindowState> {
    let state_ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *mut WindowState;
    if state_ptr.is_null() {
        None
    } else {
        Some(&*state_ptr)
    }
}

pub(super) unsafe fn window_state_mut<'a>(hwnd: HWND) -> Option<&'a mut WindowState> {
    let state_ptr = GetWindowLongPtrW(hwnd, GWLP_USERDATA) as *mut WindowState;
    if state_ptr.is_null() {
        None
    } else {
        Some(&mut *state_ptr)
    }
}

unsafe fn outer_area_should_pass_through(hwnd: HWND, state: &mut WindowState) -> bool {
    let mut cursor = POINT::default();
    if GetCursorPos(&mut cursor).is_err() {
        return false;
    }
    let mut window_rect = RECT::default();
    if GetWindowRect(hwnd, &mut window_rect).is_err() {
        return false;
    }

    let x = cursor.x - window_rect.left;
    let y = cursor.y - window_rect.top;
    let ui = state.state.snapshot().ui;
    let running = matches!(ui.mode, OverlayMode::Running);
    outer_area_should_pass_through_at(
        x,
        y,
        state.scale,
        running,
        crate::bridge::connected(),
        state.assist_h,
    )
}
