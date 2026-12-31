//! Pure overlay geometry & animation math: reset-cover animation phases,
//! calibration-progress easing, transparent-area hit testing, and initial
//! window placement. No window handles or Slint state here — just numbers,
//! which keeps the whole module unit-testable.

use ruler_core::analysis::roi::find_cost_bar_roi;
use windows::Win32::UI::WindowsAndMessaging::{GetSystemMetrics, SM_CXSCREEN, SM_CYSCREEN};

use super::{
    ASSIST_H_FULL_MAP, ASSIST_H_FULL_NO_MAP, ASSIST_H_HINT, LOGICAL_H, LOGICAL_PANEL_H,
    LOGICAL_TOOLBAR_H, LOGICAL_TOOLBAR_RIGHT_PAD, LOGICAL_TOOLBAR_TOP_GAP, LOGICAL_TOOLBAR_W,
    LOGICAL_UPDATE_BADGE_LEFT_PAD, LOGICAL_UPDATE_BADGE_W, LOGICAL_W,
};

/// Logical height of the assist block appended below the panel.
/// `mode`: 0 = none, 1 = timer hint, 2 = full assist. Must mirror
/// `assist-height` in `ui/hud.slint`.
pub(super) fn assist_logical_height(mode: u8, has_map: bool) -> f32 {
    match mode {
        1 => ASSIST_H_HINT,
        2 if has_map => ASSIST_H_FULL_MAP,
        2 => ASSIST_H_FULL_NO_MAP,
        _ => 0.0,
    }
}

/// Total logical HUD height (collapsed 82px + assist block).
pub(super) fn total_logical_height(assist_h: f32) -> f32 {
    LOGICAL_H + assist_h.max(0.0)
}

// Reset cover animation timing (compact ~0.7s total). All three phases
// use a smoothstep curve so motion eases in/out non-linearly.
const RESET_EXPAND_MS: u128 = 180;
const RESET_HOLD_MS: u128 = 260;
const RESET_CONTRACT_MS: u128 = 240;

pub(super) struct ResetPhase {
    pub(super) cover: f32,
    pub(super) top: f32,
    pub(super) text_opacity: f32,
    pub(super) done: bool,
}

/// Cubic smoothstep: 0 at t=0, 1 at t=1, zero slope at both ends.
fn smoothstep(t: f32) -> f32 {
    let t = t.clamp(0.0, 1.0);
    t * t * (3.0 - 2.0 * t)
}

/// Compute the cover/top/text-opacity for a reset animation at `elapsed`.
///
/// - Expand: bar grows top-down (top pinned at 0), text fades in with cover.
/// - Hold: full cover, full text.
/// - Contract: bar wipes downward off the bottom (bottom edge pinned, top
///   edge rises), text fades out as cover shrinks.
pub(super) fn compute_reset_phase(elapsed_ms: u128) -> ResetPhase {
    if elapsed_ms >= RESET_EXPAND_MS + RESET_HOLD_MS + RESET_CONTRACT_MS {
        return ResetPhase {
            cover: 0.0,
            top: 0.0,
            text_opacity: 0.0,
            done: true,
        };
    }
    if elapsed_ms < RESET_EXPAND_MS {
        let s = smoothstep(elapsed_ms as f32 / RESET_EXPAND_MS as f32);
        return ResetPhase {
            cover: s,
            top: 0.0,
            text_opacity: s,
            done: false,
        };
    }
    if elapsed_ms < RESET_EXPAND_MS + RESET_HOLD_MS {
        return ResetPhase {
            cover: 1.0,
            top: 0.0,
            text_opacity: 1.0,
            done: false,
        };
    }
    // Contract: cover and text recede as `smoothstep`, top rises so the
    // bottom edge (top + cover) stays pinned at 1.
    let s = smoothstep(
        (elapsed_ms - RESET_EXPAND_MS - RESET_HOLD_MS) as f32 / RESET_CONTRACT_MS as f32,
    );
    let cover = 1.0 - s;
    ResetPhase {
        cover,
        top: 1.0 - cover,
        text_opacity: cover,
        done: false,
    }
}

pub(super) fn advance_displayed_progress(displayed: f32, target: f32) -> f32 {
    let delta = target - displayed;
    if delta <= 0.0 {
        return displayed;
    }
    if delta < 0.35 {
        target
    } else {
        let step = (delta * 0.35).max(0.18).min(delta);
        displayed + step
    }
}

/// `assist_h` is the logical height of the assist block currently shown
/// (0 when in pure-timer mode). The assist block sits directly under the
/// panel; the hover toolbar follows below it.
pub(super) fn outer_area_should_pass_through_at(
    x: i32,
    y: i32,
    scale: f32,
    running: bool,
    update_available: bool,
    assist_h: f32,
) -> bool {
    let logical_y = y as f32 / scale;
    if logical_y < LOGICAL_PANEL_H {
        return false;
    }
    if assist_h > 0.0 && logical_y < LOGICAL_PANEL_H + assist_h {
        // Assist block is an opaque, interactive surface (expand link / drag).
        return false;
    }
    if running
        && toolbar_hit_zone_contains(x as f32 / scale, logical_y, update_available, assist_h)
    {
        return false;
    }
    true
}

fn toolbar_hit_zone_contains(
    logical_x: f32,
    logical_y: f32,
    update_available: bool,
    assist_h: f32,
) -> bool {
    let left = LOGICAL_W - LOGICAL_TOOLBAR_W - LOGICAL_TOOLBAR_RIGHT_PAD;
    let right = LOGICAL_W - LOGICAL_TOOLBAR_RIGHT_PAD;
    let top = LOGICAL_PANEL_H + assist_h.max(0.0);
    let bottom = top + LOGICAL_TOOLBAR_TOP_GAP + LOGICAL_TOOLBAR_H;

    let in_vertical_band = logical_y >= top && logical_y < bottom;
    if !in_vertical_band {
        return false;
    }
    let in_controls = logical_x >= left && logical_x < right;
    let in_update_badge = update_available
        && logical_x >= LOGICAL_UPDATE_BADGE_LEFT_PAD
        && logical_x < LOGICAL_UPDATE_BADGE_LEFT_PAD + LOGICAL_UPDATE_BADGE_W;
    in_controls || in_update_badge
}

/// Physical origin for a window whose panel top anchor is
/// `(anchor_left, anchor_top)`. The anchor stays put when the window fits in
/// the monitor work area (expanding downward from the panel); only when it
/// would overflow does the window clamp/shift up inside the work area. No
/// height delta is accumulated, so expanding/collapsing and map show/hide
/// always resolve to the same position without drift, and collapsing returns
/// to the anchor. Supports negative-coordinate secondary monitors.
pub(super) fn placed_origin(
    anchor_left: i32,
    anchor_top: i32,
    width: i32,
    height: i32,
    work: (i32, i32, i32, i32),
) -> (i32, i32) {
    let (work_left, work_top, work_right, work_bottom) = work;
    let left = anchor_left.clamp(work_left, (work_right - width).max(work_left));
    let top = anchor_top.clamp(work_top, (work_bottom - height).max(work_top));
    (left, top)
}

/// Returns `(left, top, width, height, base_scale)` in physical pixels.
/// `base_scale` aligns the bar height to the legacy overlay footprint; the
/// effective scale is `base_scale * scale_mult`. A persisted `pos` is used
/// when present (clamped on-screen), otherwise it anchors bottom-right.
pub(super) fn initial_geometry(
    pos: Option<(i32, i32)>,
    scale_mult: f32,
) -> (i32, i32, i32, i32, f32) {
    unsafe {
        let screen_width = GetSystemMetrics(SM_CXSCREEN);
        let screen_height = GetSystemMetrics(SM_CYSCREEN);
        let (roi_x1, roi_x2, _) = find_cost_bar_roi(screen_width, screen_height);
        let cost_bar_pixel_length = (roi_x2 - roi_x1).abs().max(180);
        let legacy_height = (cost_bar_pixel_length * 5 / 6) * 27 / 50;
        let base_scale = (legacy_height as f32 / LOGICAL_PANEL_H).clamp(1.0, 4.0);
        let effective = base_scale * scale_mult;
        let width = (LOGICAL_W * effective).round() as i32;
        let height = (LOGICAL_H * effective).round() as i32;
        let (left, top) = match pos {
            Some((x, y)) => (
                x.clamp(0, (screen_width - width).max(0)),
                y.clamp(0, (screen_height - height).max(0)),
            ),
            None => (
                (screen_width - width - 50).max(0),
                (screen_height - height - 100).max(0),
            ),
        };
        (left, top, width, height, base_scale)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn running_toolbar_zone_stays_hit_testable_below_panel() {
        let scale = 2.5;
        let x = ((LOGICAL_W - LOGICAL_TOOLBAR_RIGHT_PAD - 10.0) * scale).round() as i32;
        let y = ((LOGICAL_PANEL_H + LOGICAL_TOOLBAR_TOP_GAP + 10.0) * scale).round() as i32;

        assert!(!outer_area_should_pass_through_at(x, y, scale, true, false, 0.0));
    }

    #[test]
    fn leftmost_toolbar_button_zone_stays_hit_testable() {
        let scale = 2.5;
        let toolbar_left = LOGICAL_W - LOGICAL_TOOLBAR_W - LOGICAL_TOOLBAR_RIGHT_PAD;
        let x = ((toolbar_left + 12.0) * scale).round() as i32;
        let y = ((LOGICAL_PANEL_H + LOGICAL_TOOLBAR_TOP_GAP + 10.0) * scale).round() as i32;

        assert!(!outer_area_should_pass_through_at(x, y, scale, true, false, 0.0));
    }

    #[test]
    fn running_toolbar_bridge_stays_hit_testable() {
        let scale = 2.5;
        let x = ((LOGICAL_W - LOGICAL_TOOLBAR_RIGHT_PAD - 10.0) * scale).round() as i32;
        let y = ((LOGICAL_PANEL_H + 1.0) * scale).round() as i32;

        assert!(!outer_area_should_pass_through_at(x, y, scale, true, false, 0.0));
    }

    #[test]
    fn update_badge_zone_stays_hit_testable_when_available() {
        let scale = 2.5;
        let x = ((LOGICAL_UPDATE_BADGE_LEFT_PAD + 10.0) * scale).round() as i32;
        let y = ((LOGICAL_PANEL_H + LOGICAL_TOOLBAR_TOP_GAP + 10.0) * scale).round() as i32;

        assert!(!outer_area_should_pass_through_at(x, y, scale, true, true, 0.0));
    }

    #[test]
    fn update_badge_zone_passes_through_without_update() {
        let scale = 2.5;
        let x = ((LOGICAL_UPDATE_BADGE_LEFT_PAD + 10.0) * scale).round() as i32;
        let y = ((LOGICAL_PANEL_H + LOGICAL_TOOLBAR_TOP_GAP + 10.0) * scale).round() as i32;

        assert!(outer_area_should_pass_through_at(x, y, scale, true, false, 0.0));
    }

    #[test]
    fn lower_transparent_area_outside_toolbar_passes_through() {
        let scale = 2.5;
        let x = (20.0_f32 * scale).round() as i32;
        let y = ((LOGICAL_PANEL_H + LOGICAL_TOOLBAR_TOP_GAP + 10.0) * scale).round() as i32;

        assert!(outer_area_should_pass_through_at(x, y, scale, true, false, 0.0));
    }

    #[test]
    fn toolbar_zone_passes_through_when_not_running() {
        let scale = 2.5;
        let x = ((LOGICAL_W - LOGICAL_TOOLBAR_RIGHT_PAD - 10.0) * scale).round() as i32;
        let y = ((LOGICAL_PANEL_H + LOGICAL_TOOLBAR_TOP_GAP + 10.0) * scale).round() as i32;

        assert!(outer_area_should_pass_through_at(x, y, scale, false, false, 0.0));
    }

    #[test]
    fn displayed_progress_advances_toward_target_without_overshoot() {
        let next = advance_displayed_progress(10.0, 20.0);

        assert!(next > 10.0);
        assert!(next < 20.0);
    }

    #[test]
    fn displayed_progress_does_not_rewind_when_target_jitters_down() {
        assert_eq!(advance_displayed_progress(20.0, 18.0), 20.0);
    }

    #[test]
    fn smoothstep_hits_endpoints_and_midpoint() {
        assert_eq!(smoothstep(0.0), 0.0);
        assert_eq!(smoothstep(1.0), 1.0);
        assert!((smoothstep(0.5) - 0.5).abs() < 1e-6);
    }

    #[test]
    fn smoothstep_clamps_outside_unit_interval() {
        assert_eq!(smoothstep(-0.5), 0.0);
        assert_eq!(smoothstep(1.5), 1.0);
    }

    #[test]
    fn reset_phase_expand_starts_empty() {
        let p = compute_reset_phase(0);
        assert_eq!(p.cover, 0.0);
        assert_eq!(p.top, 0.0);
        assert_eq!(p.text_opacity, 0.0);
        assert!(!p.done);
    }

    #[test]
    fn reset_phase_expand_end_is_full() {
        // At the boundary the expand phase should report full cover.
        let p = compute_reset_phase(RESET_EXPAND_MS);
        assert!((p.cover - 1.0).abs() < 1e-6);
        assert_eq!(p.top, 0.0);
        assert!(!p.done);
    }

    #[test]
    fn reset_phase_hold_is_full_and_centered() {
        let mid_hold = RESET_EXPAND_MS + RESET_HOLD_MS / 2;
        let p = compute_reset_phase(mid_hold);
        assert_eq!(p.cover, 1.0);
        assert_eq!(p.top, 0.0);
        assert_eq!(p.text_opacity, 1.0);
        assert!(!p.done);
    }

    #[test]
    fn reset_phase_contract_keeps_bottom_edge_pinned() {
        // During the contract phase the bottom edge (top + cover) must
        // stay at 1 so the bar wipes downward without sliding.
        for ms in 0..RESET_CONTRACT_MS {
            let elapsed = RESET_EXPAND_MS + RESET_HOLD_MS + ms;
            let p = compute_reset_phase(elapsed);
            assert!(!p.done, "phase should not be done at {elapsed}ms");
            assert!(
                (p.top + p.cover - 1.0).abs() < 1e-5,
                "bottom edge drifted at {elapsed}ms: top={} cover={}",
                p.top,
                p.cover
            );
            assert!(p.cover >= 0.0 && p.cover <= 1.0);
        }
    }

    #[test]
    fn reset_phase_done_after_total_duration() {
        let total = RESET_EXPAND_MS + RESET_HOLD_MS + RESET_CONTRACT_MS;
        let p = compute_reset_phase(total);
        assert!(p.done);
    }

    #[test]
    fn assist_block_is_hit_testable_even_when_not_running() {
        let scale = 2.5;
        let x = (30.0_f32 * scale).round() as i32;
        let y = ((LOGICAL_PANEL_H + 20.0) * scale).round() as i32;

        assert!(!outer_area_should_pass_through_at(
            x,
            y,
            scale,
            false,
            false,
            assist_logical_height(1, false),
        ));
    }

    #[test]
    fn collapsed_assist_area_still_passes_through() {
        let scale = 2.5;
        let x = (30.0_f32 * scale).round() as i32;
        let y = ((LOGICAL_PANEL_H + 20.0) * scale).round() as i32;

        assert!(outer_area_should_pass_through_at(
            x, y, scale, true, false, 0.0
        ));
    }

    #[test]
    fn toolbar_follows_assist_block_downwards() {
        let scale = 2.5;
        let assist_h = assist_logical_height(2, true);
        let x = ((LOGICAL_W - LOGICAL_TOOLBAR_RIGHT_PAD - 10.0) * scale).round() as i32;
        let toolbar_y = LOGICAL_PANEL_H + assist_h + LOGICAL_TOOLBAR_TOP_GAP + 10.0;
        let y = (toolbar_y * scale).round() as i32;

        assert!(!outer_area_should_pass_through_at(
            x, y, scale, true, false, assist_h
        ));
        // The old toolbar band (y=58..82 when collapsed) is inside the assist
        // block while expanded, so it stays interactive instead of a hole.
        let old_y = ((LOGICAL_PANEL_H + LOGICAL_TOOLBAR_TOP_GAP + 10.0) * scale).round() as i32;
        assert!(!outer_area_should_pass_through_at(
            x, old_y, scale, true, false, assist_h
        ));
    }

    #[test]
    fn left_of_toolbar_below_assist_passes_through() {
        let scale = 2.5;
        let assist_h = assist_logical_height(1, false);
        let x = (10.0_f32 * scale).round() as i32;
        let y = ((LOGICAL_PANEL_H + assist_h + LOGICAL_TOOLBAR_TOP_GAP + 10.0) * scale)
            .round() as i32;

        assert!(outer_area_should_pass_through_at(
            x, y, scale, true, false, assist_h
        ));
    }

    #[test]
    fn assist_heights_match_mode_and_map_presence() {
        assert_eq!(assist_logical_height(0, false), 0.0);
        assert_eq!(assist_logical_height(1, false), ASSIST_H_HINT);
        assert_eq!(assist_logical_height(2, false), ASSIST_H_FULL_NO_MAP);
        assert_eq!(assist_logical_height(2, true), ASSIST_H_FULL_MAP);
        assert_eq!(
            total_logical_height(ASSIST_H_HINT),
            LOGICAL_H + ASSIST_H_HINT
        );
    }

    #[test]
    fn placed_origin_shifts_up_when_expanded_near_bottom() {
        let work = (0, 0, 1920, 1080);
        // Panel home visible at 875: expanded window (480) overflows the
        // bottom, so it shifts up just enough; collapsing returns to 875.
        let (_, top) = placed_origin(100, 875, 525, 480, work);
        assert_eq!(top, 1080 - 480);
        let (_, collapsed) = placed_origin(100, 875, 525, 205, work);
        assert_eq!(collapsed, 875);
    }

    #[test]
    fn placed_origin_keeps_home_top_when_space_above_exists() {
        let work = (0, 0, 1920, 1080);
        let (left, top) = placed_origin(100, 200, 525, 480, work);
        assert_eq!((left, top), (100, 200));
    }

    #[test]
    fn placed_origin_clamps_inside_work_area() {
        let work = (40, 40, 1920, 1080);
        let (left, top) = placed_origin(3000, 2000, 525, 205, work);
        assert_eq!(left, 1920 - 525);
        assert_eq!(top, 1080 - 205);
    }

    #[test]
    fn placed_origin_map_toggle_has_no_cumulative_drift() {
        let work = (0, 0, 1920, 1080);
        let base_h = 205;
        let no_map_h = 205 + (ASSIST_H_FULL_NO_MAP * 2.5).round() as i32;
        let map_h = 205 + (ASSIST_H_FULL_MAP * 2.5).round() as i32;
        // Visible home anchor (205 tall panel ends at 1080).
        let anchor = 1080 - base_h;
        let mut top = anchor;
        for _ in 0..12 {
            let (_, t1) = placed_origin(100, anchor, 525, map_h, work);
            let (_, t2) = placed_origin(100, anchor, 525, no_map_h, work);
            let (_, t3) = placed_origin(100, anchor, 525, base_h, work);
            assert_eq!(t1, 1080 - map_h);
            assert_eq!(t2, 1080 - no_map_h);
            assert_eq!(t3, anchor);
            top = t3;
        }
        assert_eq!(top, anchor);
    }

    #[test]
    fn placed_origin_supports_negative_secondary_monitor() {
        // Secondary monitor to the left of the primary: negative x, 0..1080 y.
        let work = (-1920, 0, 0, 1080);
        let anchor = 1080 - 205;
        let (left, top) = placed_origin(-900, anchor, 525, 480, work);
        assert_eq!(left, -900);
        assert_eq!(top, 1080 - 480);
        // Collapsing stays on the secondary monitor at the home anchor.
        let (left, collapsed) = placed_origin(-900, anchor, 525, 205, work);
        assert_eq!((left, collapsed), (-900, anchor));
    }
}
