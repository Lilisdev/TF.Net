//! Fixed-window counters for the limits of §12.

use std::net::IpAddr;
use std::time::{Duration, Instant};

/// A fixed window that starts at its first hit. `start` is None until then, so no code ever computes
/// an `Instant` in the past: `Instant - Duration` panics on a host up for less than that duration.
#[derive(Clone, Copy, Debug, Default)]
pub struct Window {
    start: Option<Instant>,
    count: u64,
}

impl Window {
    pub fn new() -> Self {
        Window::default()
    }

    fn expired(&self, now: Instant, period: Duration) -> bool {
        self.start.is_none_or(|start| now.saturating_duration_since(start) >= period)
    }

    /// Adds `amount` to the current window and tells whether the total stays within `limit`.
    pub fn hit(&mut self, now: Instant, period: Duration, amount: u64, limit: u64) -> bool {
        if self.expired(now, period) {
            self.start = Some(now);
            self.count = 0;
        }
        self.count += amount;
        self.count <= limit
    }

    pub fn count_in(&self, now: Instant, period: Duration) -> u64 {
        if self.expired(now, period) {
            0
        } else {
            self.count
        }
    }

    /// Seconds until the current window ends (at least 1), for `error.retry_after_s`.
    pub fn retry_after_s(&self, now: Instant, period: Duration) -> u64 {
        let left = match self.start {
            Some(start) => period.saturating_sub(now.saturating_duration_since(start)),
            None => Duration::ZERO,
        };
        left.as_secs_f64().ceil().max(1.0) as u64
    }
}

/// An IP address prefix that §13 limits as one: /24 for IPv4, /56 for IPv6.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum Prefix {
    V4([u8; 3]),
    V6([u8; 7]),
}

impl Prefix {
    pub fn of(ip: IpAddr) -> Prefix {
        let ip = match ip {
            IpAddr::V6(v6) => v6.to_ipv4_mapped().map(IpAddr::V4).unwrap_or(IpAddr::V6(v6)),
            v4 => v4,
        };
        match ip {
            IpAddr::V4(v4) => {
                let o = v4.octets();
                Prefix::V4([o[0], o[1], o[2]])
            }
            IpAddr::V6(v6) => {
                let mut p = [0u8; 7];
                p.copy_from_slice(&v6.octets()[..7]);
                Prefix::V6(p)
            }
        }
    }
}

/// Per-session message rate: `rate_limited` over the limit, close after being over for `rate_close`.
#[derive(Debug, Default)]
pub struct MessageRate {
    window: Window,
    window_over: bool,
    over_since: Option<Instant>,
}

pub enum RateVerdict {
    Allowed,
    /// Over the limit; `notify` is true for the first excess message of the window only.
    Limited {
        notify: bool,
    },
    Close,
}

impl MessageRate {
    pub fn new() -> Self {
        MessageRate { window: Window::new(), window_over: false, over_since: None }
    }

    pub fn check(&mut self, now: Instant, per_second: u32, rate_close: Duration) -> RateVerdict {
        let second = Duration::from_secs(1);
        if self.window.expired(now, second) {
            if !self.window_over {
                self.over_since = None;
            }
            self.window_over = false;
        }
        if self.window.hit(now, second, 1, per_second as u64) {
            return RateVerdict::Allowed;
        }
        let since = *self.over_since.get_or_insert(now);
        if now.duration_since(since) >= rate_close {
            return RateVerdict::Close;
        }
        let notify = !self.window_over;
        self.window_over = true;
        RateVerdict::Limited { notify }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A period longer than any uptime: a window that computed `now - period` would panic here, on
    /// every platform (`Instant - Duration::MAX` overflows even where `Instant` may go below boot).
    #[test]
    fn windows_never_reach_before_the_first_hit() {
        let huge = Duration::MAX;
        let now = Instant::now();
        let mut w = Window::new();
        assert_eq!(w.count_in(now, huge), 0);
        assert!(w.hit(now, huge, 1, 1), "the first hit opens the window");
        assert!(!w.hit(now, huge, 1, 1), "the second hit in the same window is over the limit");
        assert_eq!(w.count_in(now, huge), 2);
        assert!(w.retry_after_s(now, Duration::from_secs(60)) >= 59);
        let mut rate = MessageRate::new();
        assert!(matches!(rate.check(now, 1, huge), RateVerdict::Allowed));
    }

    #[test]
    fn prefixes_group_ipv4_slash24_and_ipv6_slash56() {
        assert_eq!(Prefix::of("10.1.2.3".parse().unwrap()), Prefix::of("10.1.2.200".parse().unwrap()));
        assert_ne!(Prefix::of("10.1.2.3".parse().unwrap()), Prefix::of("10.1.3.3".parse().unwrap()));
        assert_eq!(Prefix::of("2001:db8:0:1ff::1".parse().unwrap()), Prefix::of("2001:db8:0:1aa::9".parse().unwrap()));
        assert_ne!(Prefix::of("2001:db8:0:100::1".parse().unwrap()), Prefix::of("2001:db8:0:200::1".parse().unwrap()));
        assert_eq!(Prefix::of("::ffff:10.1.2.3".parse().unwrap()), Prefix::of("10.1.2.9".parse().unwrap()));
    }
}
