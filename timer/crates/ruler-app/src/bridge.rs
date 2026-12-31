//! In-process pull channel for the companion. The host calls [`reset`] once,
//! then [`poll`] with a request byte and reusable buffers. No pipe, no thread
//! and no pixel processing on the analyzer thread.
use ruler_core::{
    analysis::scanner::{BattleState, PixelFormat},
    pipeline::frame::{bytes_per_pixel, Frame},
};
use std::{
    sync::{
        atomic::{AtomicBool, AtomicI32, Ordering},
        Arc, Mutex, OnceLock,
    },
    time::{Duration, Instant},
};
static LINK: OnceLock<Mutex<Live>> = OnceLock::new();
static RECORD: AtomicBool = AtomicBool::new(false);
static PREV: AtomicI32 = AtomicI32::new(0);
#[derive(Default, Clone)]
struct Live {
    frame: Option<Frame>,
    // The recorder may briefly lag while scheduling a click. Keep only
    // references to the most recent frames, never allocate a second screenshot.
    burst: bool,
    pending: std::collections::VecDeque<(Instant, i32, i32, Frame)>,
    updated: Option<Instant>,
    last: Option<Instant>,
    session: i32,
    armed: bool,
    hints: i32,
    elapsed: i32,
    logical: i32,
    total: i32,
    w: i32,
    h: i32,
    id: i32,
    phase: i32,
    active: bool,
}
fn live() -> &'static Mutex<Live> {
    LINK.get_or_init(|| Mutex::new(Live::default()))
}
fn lock_live() -> std::sync::MutexGuard<'static, Live> {
    live()
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}
pub fn enabled() -> bool {
    RECORD.load(Ordering::Acquire)
}
/// Reset the shared live state, the previous burst frame id and RECORD, and
/// drop all retained frame references. Called by the host before polling.
pub fn reset() {
    *lock_live() = Live::default();
    PREV.store(0, Ordering::Release);
    RECORD.store(false, Ordering::Release);
}
pub fn publish(frame: &Frame, state: BattleState, elapsed: i32, logical: Option<i32>, total: i32) {
    let link = live();
    let mut v = link.lock().unwrap();
    let now = Instant::now();
    let begin = state == BattleState::BattleBegin;
    let battle = state.is_in_battle() || begin || state == BattleState::AdjustingOperatorFacing;
    if battle {
        // The pause menu may hide the HUD for minutes. Only an actual new
        // title (or the very first battle) opens another recording session.
        if v.session == 0 || (begin && v.armed) {
            v.session = v.session.wrapping_add(1);
            v.pending.clear();
        }
        v.armed = !begin;
        v.last = Some(now);
    }
    v.hints = if begin {
        32
    } else if !battle {
        16
    } else {
        64
    };
    if !battle && enabled() && v.session != 0 && blackout(frame) {
        v.hints |= 128;
    }
    if battle && !begin && enabled() && likely_banner(frame) {
        v.hints |= 256;
    }
    v.active = v
        .last
        .is_some_and(|last| now.duration_since(last) < Duration::from_millis(1800));
    v.phase = interaction_phase(state);
    v.updated = Some(now);
    v.id = v.id.wrapping_add(1);
    // For black frames the low 16 bits of the latest id disambiguate
    // repeated polls. Burst reads report sample age instead of an id.
    if v.hints & 128 != 0 {
        v.hints |= (v.id & 0xffff) << 10;
    }
    v.elapsed = elapsed;
    v.logical = logical.unwrap_or(0);
    v.total = total;
    if !v.active || v.w != frame.width as i32 || v.h != frame.height as i32 {
        v.pending.clear();
    }
    v.w = frame.width as i32;
    v.h = frame.height as i32;
    // Retain one reference while the recorder watches a result or a long
    // pause menu. No image copies, history or disk writes on this path.
    v.frame = if enabled() && v.session != 0 {
        if v.burst && v.active {
            let capacity = (48usize * 1024 * 1024 / frame.data.len().max(1)).clamp(1, 4);
            while v.pending.len() >= capacity {
                v.pending.pop_front();
            }
            let id = v.id;
            let phase = v.phase;
            v.pending.push_back((now, id, phase, frame.clone()));
        }
        Some(frame.clone())
    } else {
        None
    };
}
// Some stages leave the speed and pause buttons visible behind the
// scrolling MISSION banner. This sparse gate only requests OCR; it can
// never decide victory, defeat or a session boundary by itself.
fn likely_banner(frame: &Frame) -> bool {
    let (w, h) = (frame.width as usize, frame.height as usize);
    let step = bytes_per_pixel(frame.format) as usize;
    if w < 160 || h < 90 || frame.data.len() < w * h * step {
        return false;
    }
    let (r, b) = if frame.format == PixelFormat::Rgba {
        (0, 2)
    } else {
        (2, 0)
    };
    let mut white = 0;
    let mut dark = 0;
    let mut red = 0;
    let mut edges = 0;
    for row in 0..22 {
        let base = (h - 1 - (row * 10 + 280) * h / 720) * w;
        let mut prior = false;
        for x in 0..128 {
            let i = (base + (x * 2 + 1) * w / 256) * step;
            let (rr, g, bb) = (frame.data[i + r], frame.data[i + 1], frame.data[i + b]);
            let high = rr.min(g).min(bb) > 216;
            if high != prior {
                edges += 1;
            }
            prior = high;
            if high {
                white += 1;
            }
            if rr > 176 && g.max(bb) < rr / 2 {
                red += 1;
            }
            if rr.max(g).max(bb) < 66 {
                dark += 1;
            }
        }
    }
    (white > 100 && edges > 130 && dark > 1120) || (red > 200 && dark > 1540)
}
fn blackout(frame: &Frame) -> bool {
    let (w, h) = (frame.width as usize, frame.height as usize);
    let step = bytes_per_pixel(frame.format) as usize;
    if w < 160 || h < 90 || frame.data.len() < w * h * step {
        return false;
    }
    let mut lit = 0;
    for row in 0..12 {
        for col in 0..20 {
            let i = ((row * 2 + 1) * h / 24 * w + (col * 2 + 1) * w / 40) * step;
            if frame.data[i..i + 3].iter().any(|&p| p > 26) {
                lit += 1;
                if lit > 13 {
                    return false;
                }
            }
        }
    }
    true
}
fn dimensions(w: i32, h: i32) -> (i32, i32) {
    if w < 300 || h < 180 || w > 16384 || h > 8192 {
        return (0, 0);
    }
    let r = 1f64.min(720. / h as f64).min(2560. / w as f64);
    ((w as f64 * r).round() as i32, (h as f64 * r).round() as i32)
}
// State bits belong to the sampled image (including queued images), not
// the possibly newer clock. Bit 0 remains the user's reopen request.
fn interaction_phase(state: BattleState) -> i32 {
    use BattleState::*;
    match state {
        AdjustingOperatorFacing => 2,
        DeployingOperator => 4,
        OneXRunning | TwoXRunning | OneXPaused | TwoXPaused => 8,
        _ => 0,
    }
}
/// Produce one response for a C/S/E/D/M/P/R request. `header` receives the
/// original 12 i32 header; `pixels` receives at most `dw * dh * 4` bytes
/// written directly into the caller's reusable buffer (no intermediate copy).
pub fn poll(req: u8, header: &mut [i32; 12], pixels: &mut [u8]) -> Result<(), String> {
    if !matches!(req, b'C' | b'S' | b'E' | b'D' | b'M' | b'P' | b'R') {
        return Err(format!("unsupported request byte 0x{:02x}", req));
    }
    // S requests one clean game image for map calibration. It uses the
    // same game capture, independent of the recording and desktop focus.
    let snapshot = req == b'S';
    let result = req == b'E';
    // D is used sparingly during a card drag. Gadgets may have no blue HP badge.
    let drag = req == b'D';
    let phase_aware = matches!(req, b'D' | b'M' | b'P' | b'S');
    let burst = drag || matches!(req, b'B' | b'M');
    let recording = result || snapshot || burst || matches!(req, b'F' | b'R' | b'P');
    RECORD.store(recording, Ordering::Release);
    let mut age = 0i32;
    let v = {
        let mut live = lock_live();
        if !recording {
            live.frame = None;
        }
        if !result {
            live.burst = burst;
        }
        if !burst && !result {
            live.pending.clear();
        }
        let mut v = live.clone();
        if burst {
            while let Some((at, id, phase, frame)) = live.pending.pop_front() {
                if id != PREV.load(Ordering::Relaxed) && at.elapsed() < Duration::from_millis(115) {
                    v.frame = Some(frame);
                    v.id = id;
                    v.phase = phase;
                    v.updated = Some(at);
                    break;
                }
            }
            age = v
                .updated
                .map(|at| at.elapsed().as_millis().min(750) as i32)
                .unwrap_or(0);
        }
        v
    };
    let fresh = v
        .updated
        .is_some_and(|t| t.elapsed() < Duration::from_millis(750));
    let active = fresh && v.active;
    let (w, h) = dimensions(v.w, v.h);
    // -1 = no new sample, 0 = fresh negative observation, positive = image size.
    let mut len = -1i32;
    if (active || (result && fresh))
        && w > 0
        && (result || snapshot || ((burst || req == b'P') && PREV.load(Ordering::Relaxed) != v.id))
    {
        if let Some(frame) = v.frame.as_ref() {
            len = sample(frame, w as usize, h as usize, pixels, drag || snapshot || result)?;
            if !result {
                PREV.store(v.id, Ordering::Relaxed);
            }
        }
    }
    let flags = v.hints | if phase_aware { v.phase } else { 0 };
    *header = [
        0x33524341,
        v.elapsed,
        v.logical,
        v.total,
        w,
        h,
        if burst { age } else { v.id },
        v.session,
        active as i32,
        fresh as i32,
        flags,
        len,
    ];
    Ok(())
}
// Input is bottom-up. Reject frames without an HP badge before resampling.
// Returns the number of bytes written into `buf` (0 = gated out, no write).
fn sample(
    frame: &Frame,
    dw: usize,
    dh: usize,
    buf: &mut [u8],
    drag: bool,
) -> Result<i32, String> {
    let (w, h) = (frame.width as usize, frame.height as usize);
    let step = bytes_per_pixel(frame.format) as usize;
    let rgb = frame.format == PixelFormat::Rgba;
    let (red, blue) = if rgb { (0, 2) } else { (2, 0) };
    let src = frame.data.as_slice();
    if src.len() < w * h * step {
        return Ok(0);
    }
    let s = (h as f64 / 580.).min(w as f64 / 1031.);
    let stride = (s * 3.).round().max(1.) as usize;
    let mut hits = 0;
    'probe: for y in (h * 30 / 100..h * 60 / 100).step_by(stride) {
        let row = (h - 1 - y) * w;
        for x in ((s * 230.) as usize..(s * 415.) as usize).step_by(stride) {
            let i = (row + x) * step;
            let r = src[i + red] as i32;
            let g = src[i + 1] as i32;
            let b = src[i + blue] as i32;
            if r < 90
                && b >= 106
                && b - r > 89
                && g - r > 47
                && (8 * (g - r) - 5 * (b - r)).abs() < 132
            {
                hits += 1;
                if hits >= 14 {
                    break 'probe;
                }
            }
        }
    }
    if !drag && hits < 14 {
        return Ok(0);
    }
    let total = dw
        .checked_mul(dh)
        .and_then(|n| n.checked_mul(4))
        .ok_or_else(|| "sample size overflow".to_string())?;
    if buf.len() < total {
        return Err("pixels buffer too small".to_string());
    }
    let sx = ((w as u64) << 20) / dw as u64;
    for y in 0..dh {
        let row = (h - 1 - (y * h + h / 2) / dh) * w * step;
        let dst = &mut buf[y * dw * 4..(y + 1) * dw * 4];
        if w == dw && frame.format == PixelFormat::Bgra {
            dst.copy_from_slice(&src[row..row + dw * 4]);
            continue;
        }
        for (x, d) in dst.chunks_exact_mut(4).enumerate() {
            let i = row + (((x as u64 * sx + sx / 2) >> 20) as usize) * step;
            d[0] = src[i + blue];
            d[1] = src[i + 1];
            d[2] = src[i + red];
            d[3] = 255;
        }
    }
    Ok(total as i32)
}

#[cfg(test)]
mod tests {
    use super::*;
    fn panel(format: PixelFormat, present: bool) -> Frame {
        let step = bytes_per_pixel(format) as usize;
        let (w, h) = (1920usize, 1080usize);
        let mut data = vec![0u8; w * h * step];
        if present {
            for y in 350..386 {
                for x in 560..700 {
                    let i = ((h - 1 - y) * w + x) * step;
                    let color = if format == PixelFormat::Rgba {
                        [0, 125, 200]
                    } else {
                        [200, 125, 0]
                    };
                    data[i..i + 3].copy_from_slice(&color);
                }
            }
        }
        Frame {
            id: 1,
            width: w as u32,
            height: h as u32,
            format,
            capture_duration_us: 0,
            capture_timestamp_ns: 0,
            data: Arc::new(data),
        }
    }
    static TEST_LOCK: Mutex<()> = Mutex::new(());
    fn test_reset() -> std::sync::MutexGuard<'static, ()> {
        let guard = TEST_LOCK
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner());
        reset();
        guard
    }
    #[test]
    fn bridge_rejects_empty_and_normalizes_all_backends() {
        let (w, h) = dimensions(1920, 1080);
        assert_eq!((w, h), (1280, 720));
        let mut out = vec![0u8; 1280 * 720 * 4];
        for fmt in [PixelFormat::Rgba, PixelFormat::Bgra, PixelFormat::Bgr] {
            out.fill(0);
            assert_eq!(
                sample(&panel(fmt, false), 1280, 720, &mut out, false).unwrap(),
                0
            );
            assert!(out.iter().all(|&b| b == 0), "gated frame writes nothing");
            assert_eq!(
                sample(&panel(fmt, false), 1280, 720, &mut out, true).unwrap(),
                1280 * 720 * 4
            );
            out.fill(0);
            assert_eq!(
                sample(&panel(fmt, true), 1280, 720, &mut out, false).unwrap(),
                1280 * 720 * 4
            );
            let i = (242 * 1280 + 400) * 4;
            assert_eq!(&out[i..i + 3], &[200, 125, 0]);
            assert_eq!(out[i + 3], 255);
        }
    }
    #[test]
    fn manual_snapshot_bypasses_panel_gate() {
        let mut out = vec![0u8; 1280 * 720 * 4];
        assert_eq!(
            sample(&panel(PixelFormat::Bgra, false), 1280, 720, &mut out, true).unwrap(),
            1280 * 720 * 4
        );
    }
    #[test]
    fn sample_rejects_short_output_buffer_without_panic() {
        let mut small = [0u8; 16];
        assert!(sample(
            &panel(PixelFormat::Bgra, false),
            1280,
            720,
            &mut small,
            true
        )
        .is_err());
    }
    #[test]
    fn distinguishing_card_aim_and_confirmed_return() {
        assert_eq!(interaction_phase(BattleState::AdjustingOperatorFacing), 2);
        assert_eq!(interaction_phase(BattleState::DeployingOperator), 4);
        assert_eq!(interaction_phase(BattleState::OneXPaused), 8);
        assert_eq!(interaction_phase(BattleState::PointTwoXRunning), 0);
        assert_eq!(interaction_phase(BattleState::NotInBattle), 0);
    }
    #[test]
    fn result_gate_requires_text_like_contrast() {
        let mut f = panel(PixelFormat::Bgra, false);
        assert!(!likely_banner(&f));
        let mut image = vec![0; 1920 * 1080 * 4];
        for y in 370..620 {
            for x in 400..1300 {
                if x % 50 < 20 {
                    let i = (1920 * y + x) * 4;
                    image[i..i + 3].fill(252);
                }
            }
        }
        f.data = Arc::new(image);
        assert!(likely_banner(&f));
    }
    #[test]
    fn sparse_blackout_is_not_a_battle_result_by_itself() {
        assert!(blackout(&panel(PixelFormat::Bgr, false)));
        let mut f = panel(PixelFormat::Bgra, false);
        f.data = Arc::new(vec![35; 1920 * 1080 * 4]);
        assert!(!blackout(&f));
    }
    #[test]
    fn reset_clears_live_record_and_previous_sample() {
        let _guard = test_reset();
        let f = panel(PixelFormat::Bgra, false);
        RECORD.store(true, Ordering::Release);
        publish(&f, BattleState::OneXRunning, 12, Some(3), 30);
        {
            let v = lock_live();
            assert!(v.active && v.frame.is_some() && v.session == 1 && v.id == 1);
            PREV.store(1, Ordering::Release);
        }
        reset();
        let v = lock_live();
        assert!(!v.active && !v.burst && v.frame.is_none() && v.pending.is_empty());
        assert_eq!(v.session, 0);
        assert_eq!(v.id, 0);
        assert_eq!(v.elapsed, 0);
        drop(v);
        assert_eq!(PREV.load(Ordering::Acquire), 0);
        assert!(!enabled());
    }
    #[test]
    fn poll_returns_header_semantics_and_avoids_duplicate_frames() {
        let _guard = test_reset();
        let f = panel(PixelFormat::Bgra, true);
        RECORD.store(true, Ordering::Release);
        publish(&f, BattleState::OneXRunning, 90, Some(5), 31);
        let mut header = [0i32; 12];
        let mut pixels = vec![0u8; 1280 * 720 * 4];
        poll(b'P', &mut header, &mut pixels).unwrap();
        assert_eq!(header[0], 0x33524341);
        assert_eq!(&header[1..6], &[90, 5, 31, 1280, 720]);
        assert_eq!(header[6], 1);
        assert_eq!(header[7], 1);
        assert_eq!(header[8], 1);
        assert_eq!(header[9], 1);
        assert_eq!(header[10] & 496, 64);
        assert_eq!(header[10] & 14, 8);
        assert_eq!(header[11], 1280 * 720 * 4);
        // Same frame id on the next P poll: header still fresh, no new pixels.
        pixels.fill(7);
        poll(b'P', &mut header, &mut pixels).unwrap();
        assert_eq!(header[11], -1);
        assert!(pixels.iter().all(|&b| b == 7));
        // S bypasses the previous-frame gate for map calibration.
        poll(b'S', &mut header, &mut pixels).unwrap();
        assert_eq!(header[11], 1280 * 720 * 4);
        // C is a clock-only request: drops the retained frame and clears RECORD.
        poll(b'C', &mut header, &mut pixels).unwrap();
        assert_eq!(header[11], -1);
        assert!(!enabled());
        assert!(lock_live().frame.is_none());
        // U (merged HUD) and Q (pipe quit) are not part of the local protocol.
        assert!(poll(b'U', &mut header, &mut pixels).is_err());
        assert!(poll(b'Q', &mut header, &mut pixels).is_err());
    }
    #[test]
    fn burst_queue_is_bounded_and_replayed_once() {
        let _guard = test_reset();
        let f = panel(PixelFormat::Bgra, true);
        RECORD.store(true, Ordering::Release);
        publish(&f, BattleState::OneXRunning, 90, Some(5), 31);
        let mut header = [0i32; 12];
        let mut pixels = vec![0u8; 1280 * 720 * 4];
        poll(b'P', &mut header, &mut pixels).unwrap();
        assert_eq!(header[11], 1280 * 720 * 4);
        // M switches the live state into burst mode; no pending frame yet.
        poll(b'M', &mut header, &mut pixels).unwrap();
        assert_eq!(header[11], -1);
        for _ in 0..10 {
            publish(&f, BattleState::OneXRunning, 90, Some(5), 31);
        }
        assert_eq!(lock_live().pending.len(), 4);
        poll(b'M', &mut header, &mut pixels).unwrap();
        assert_eq!(header[11], 1280 * 720 * 4);
        assert!(header[6] >= 0, "burst reads report sample age");
        assert!(header[6] < 750);
        // Remaining queued ids replay once each, then the queue is empty.
        for _ in 0..3 {
            poll(b'M', &mut header, &mut pixels).unwrap();
            assert_eq!(header[11], 1280 * 720 * 4);
        }
        poll(b'M', &mut header, &mut pixels).unwrap();
        assert_eq!(header[11], -1);
    }
    #[test]
    fn bridge_clock_only_no_pixels_and_stable_session() {
        let _guard = test_reset();
        let f = panel(PixelFormat::Rgba, false);
        publish(&f, BattleState::OneXRunning, 90, Some(5), 31);
        {
            let v = lock_live();
            assert!(v.active && v.frame.is_none() && v.session == 1 && v.elapsed == 90);
        }
        RECORD.store(true, Ordering::Release);
        lock_live().burst = true;
        for _ in 0..8 {
            publish(&f, BattleState::OneXRunning, 90, Some(5), 31);
        }
        assert_eq!(lock_live().pending.len(), 4);
        publish(&f, BattleState::AdjustingOperatorFacing, 91, None, 31);
        publish(&f, BattleState::NotInBattle, 91, None, 31);
        {
            let v = lock_live();
            assert!(v.active && v.frame.is_some() && v.session == 1);
        }
        lock_live().last = Some(Instant::now() - Duration::from_secs(12));
        publish(&f, BattleState::NotInBattle, 90, None, 31);
        {
            let v = lock_live();
            assert!(!v.active && v.frame.is_some() && v.hints & 16 != 0);
        }
        publish(&f, BattleState::TwoXPaused, 90, None, 31);
        assert_eq!(lock_live().session, 1);
        publish(&f, BattleState::BattleBegin, 0, None, 30);
        publish(&f, BattleState::BattleBegin, 0, None, 30);
        assert_eq!(lock_live().session, 2);
        publish(&f, BattleState::OneXRunning, 4, None, 30);
        RECORD.store(false, Ordering::Release);
        publish(&f, BattleState::BattleBegin, 0, None, 30);
        let v = lock_live();
        assert!(v.active && v.frame.is_none() && v.session == 3 && v.pending.is_empty());
    }
}
