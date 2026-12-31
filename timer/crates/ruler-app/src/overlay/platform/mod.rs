//! Windows native overlay: a layered top-most HUD window plus its right-click
//! context-menu popup, both software-rendered through Slint.
//!
//! Split by responsibility:
//! - [`geometry`] pure layout/animation math (unit-tested, no window handles)
//! - [`hud`]      the HUD window: lifecycle, message loop, painting, pointer
//! - [`menu`]     the context-menu popup: lifecycle, inline-edit keyboard
//!
//! This module owns only the constants shared across those pieces.

mod geometry;
mod hud;
mod menu;

pub(crate) use hud::run;

const OVERLAY_TIMER_INTERVAL_MS: u32 = 16;

// Fixed logical design size of `hud.slint`. Physical size = logical * scale.
// The panel height stays the scale anchor; extra host height is for controls
// rendered outside the panel, not extra internal HUD content.
const LOGICAL_W: f32 = 210.0;
const LOGICAL_PANEL_H: f32 = 56.0;
// Collapsed (pure timer) height = panel + toolbar gap + toolbar.
const LOGICAL_H: f32 = 82.0;
// Assist block appended directly below the panel (same 210 logical width).
// Must match `assist-height` in `ui/hud.slint`.
const ASSIST_H_HINT: f32 = 88.0;
const ASSIST_H_FULL_NO_MAP: f32 = 120.0;
const ASSIST_H_FULL_MAP: f32 = 196.0;
// Keep this in sync with the toolbar `width` in `ui/hud.slint`; hit-testing
// uses the same rect for the transparent window extension.
const LOGICAL_TOOLBAR_W: f32 = 134.0;
const LOGICAL_UPDATE_BADGE_W: f32 = 48.0;
const LOGICAL_UPDATE_BADGE_LEFT_PAD: f32 = 4.0;
const LOGICAL_TOOLBAR_H: f32 = 24.0;
const LOGICAL_TOOLBAR_RIGHT_PAD: f32 = 4.0;
const LOGICAL_TOOLBAR_TOP_GAP: f32 = 2.0;
