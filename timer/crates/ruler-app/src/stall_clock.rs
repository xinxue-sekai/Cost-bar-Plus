//! Supplemental clock for a stationary DP gauge. The fp24 tracker still owns
//! the actual gauge phase. Only correct elapsed time, once, at the producer.
use ruler_core::analysis::scanner::BattleState;
const SECOND: u64 = 1_000_000_000;
#[derive(Default)]
pub(crate) struct StallClock {
    at: Option<u64>,
    rate: u64,
    accrued: u64, // nano-frames, including any confirmation delay
    pub(crate) estimating: bool,
}
impl StallClock {
    /// Return a signed correction to the advance already applied by the bar.
    pub(crate) fn tick(&mut self, ns: u64, state: BattleState, observed: i32) -> i32 {
        use BattleState::*;
        let rate = match state {
            OneXRunning => 30,
            TwoXRunning => 60,
            PointTwoXRunning => 6,
            OneXPaused | TwoXPaused | PointTwoXPaused => 0,
            _ => {
                *self = Self::default();
                return 0;
            }
        };
        let old = self.at.replace(ns);
        let prev_rate = std::mem::replace(&mut self.rate, rate);
        let Some(dt) = old
            .and_then(|t| ns.checked_sub(t))
            .filter(|&v| v <= 300_000_000)
        else {
            self.accrued = 0;
            self.estimating = false;
            return 0;
        };
        // No time accrues across a pause, a dropped stream, or an explicit reset.
        self.accrued = self.accrued.saturating_add(dt * prev_rate);
        if !self.estimating {
            if rate == 0 || observed > 0 {
                self.accrued = 0;
                return 0;
            }
            if self.accrued < 3 * SECOND {
                return 0;
            }
            self.estimating = true;
        }
        let advanced = (self.accrued / SECOND) as i32;
        self.accrued %= SECOND;
        if observed > 0 && rate > 0 {
            // On first motion the image analyzer can jump across an entire
            // cycle to re-lock. That interval was already counted.
            self.estimating = false;
            self.accrued = 0;
        }
        advanced - observed
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    use BattleState::*;
    fn run(c: &mut StallClock, s: BattleState, start: u64, n: u64) -> i32 {
        (0..n).map(|i| c.tick((start + i) * 10_000_000, s, 0)).sum()
    }
    #[test]
    fn full_and_empty_static_bars_keep_ticking() {
        for (state, frames) in [(OneXRunning, 30), (TwoXRunning, 60), (PointTwoXRunning, 6)] {
            let mut c = StallClock::default();
            assert_eq!(run(&mut c, state, 0, 101), frames);
            assert!(c.estimating);
        }
    }
    #[test]
    fn speed_switch_and_pause() {
        let mut c = StallClock::default();
        assert_eq!(
            run(&mut c, OneXRunning, 0, 100)
                + run(&mut c, TwoXRunning, 100, 100)
                + run(&mut c, TwoXPaused, 200, 100),
            90
        );
        assert_eq!(run(&mut c, TwoXPaused, 300, 200), 0);
        assert_eq!(run(&mut c, TwoXRunning, 500, 101), 60);
        assert_eq!(c.tick(6_010_000_000, TwoXRunning, 19) + 19, 0);
        assert!(!c.estimating);
        assert_eq!(c.tick(6_020_000_000, TwoXRunning, 1), 0);
    }
    #[test]
    fn short_repeats_and_real_motion_need_no_correction() {
        let mut c = StallClock::default();
        for i in 0..300 {
            assert_eq!(c.tick(i * 16_666_667, OneXRunning, (i % 2) as i32), 0);
        }
        assert!(!c.estimating);
    }
    #[test]
    fn disconnect_reset_and_nonbattle_never_accumulate() {
        for state in [
            NotInBattle,
            BeforeOrAfterBattle,
            AdjustingOperatorFacing,
            BattleBegin,
        ] {
            let mut c = StallClock::default();
            assert_eq!(run(&mut c, OneXRunning, 0, 101), 30);
            assert_eq!(run(&mut c, state, 101, 60), 0);
            assert!(!c.estimating);
            assert_eq!(c.tick(9 * SECOND, TwoXRunning, 0), 0);
            assert_eq!(c.tick(14 * SECOND, TwoXRunning, 0), 0);
        }
    }
}
