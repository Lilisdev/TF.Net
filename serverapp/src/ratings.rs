//! Glicko-2 ratings (§10, §11), persisted as JSON in the data directory.

use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::PathBuf;

const SCALE: f64 = 173.7178;
const TAU: f64 = 0.5;
const EPSILON: f64 = 1e-6;
pub const START_RATING: f64 = 1500.0;
pub const START_DEVIATION: f64 = 350.0;
pub const START_VOLATILITY: f64 = 0.06;

#[derive(Clone, Copy, Debug, PartialEq, Serialize, Deserialize)]
pub struct Rating {
    pub rating: f64,
    pub deviation: f64,
    pub volatility: f64,
    pub matches: u32,
}

impl Default for Rating {
    fn default() -> Self {
        Rating { rating: START_RATING, deviation: START_DEVIATION, volatility: START_VOLATILITY, matches: 0 }
    }
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
pub struct PlayerRecord {
    pub name: String,
    /// Queue → rating.
    pub ratings: BTreeMap<String, Rating>,
    /// What §10 asks servers to record; an operator may stop rating or matching repeat offenders.
    #[serde(default)]
    pub conduct: Conduct,
}

/// Matches of one player that ended disputed, where its device reported a desync, or where its
/// device sent no result.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Conduct {
    pub disputes: u32,
    pub desyncs: u32,
    pub missing_results: u32,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
pub struct RatingFile {
    pub players: BTreeMap<String, PlayerRecord>,
}

pub struct Ratings {
    path: PathBuf,
    pub file: RatingFile,
    /// Changed since the last snapshot; the saver writes it outside the hub lock.
    dirty: bool,
}

impl Ratings {
    pub fn load(path: PathBuf) -> Result<Ratings, String> {
        let file = match std::fs::read_to_string(&path) {
            Ok(text) => serde_json::from_str(&text).map_err(|e| format!("ratings file {}: {e}", path.display()))?,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => RatingFile::default(),
            Err(e) => return Err(format!("ratings file {}: {e}", path.display())),
        };
        Ok(Ratings { path, file, dirty: false })
    }

    /// A copy to write when something changed since the last one. Taken under the hub lock; the
    /// write itself happens outside it (`write_snapshot`).
    pub fn take_snapshot(&mut self) -> Option<(PathBuf, RatingFile)> {
        if !std::mem::take(&mut self.dirty) {
            return None;
        }
        Some((self.path.clone(), self.file.clone()))
    }

    pub fn get(&self, player_id: &str, queue: &str) -> Rating {
        self.file.players.get(player_id).and_then(|p| p.ratings.get(queue)).copied().unwrap_or_default()
    }

    /// Counts one ended match in a player's conduct record (nothing when all three are false).
    pub fn record_conduct(&mut self, player_id: &str, name: &str, disputed: bool, desync: bool, missing: bool) {
        if !(disputed || desync || missing) {
            return;
        }
        let record = self.file.players.entry(player_id.to_string()).or_default();
        if record.name.is_empty() {
            record.name = name.to_string();
        }
        record.conduct.disputes += disputed as u32;
        record.conduct.desyncs += desync as u32;
        record.conduct.missing_results += missing as u32;
        self.dirty = true;
    }

    /// Rates one match. `players` are (player_id, name, place) with place 1 first; each pair of players
    /// counts as one game: the better (lower) place wins, equal places draw. Every update uses the
    /// ratings before the match.
    pub fn rate_match(&mut self, queue: &str, players: &[(String, String, u64)]) {
        let before: Vec<Rating> = players.iter().map(|(id, _, _)| self.get(id, queue)).collect();
        for (i, (id, name, place)) in players.iter().enumerate() {
            let games: Vec<(Rating, f64)> = players
                .iter()
                .enumerate()
                .filter(|(j, _)| *j != i)
                .map(|(j, (_, _, other))| {
                    let s = match place.cmp(other) {
                        std::cmp::Ordering::Less => 1.0,
                        std::cmp::Ordering::Equal => 0.5,
                        std::cmp::Ordering::Greater => 0.0,
                    };
                    (before[j], s)
                })
                .collect();
            let mut updated = glicko2(before[i], &games);
            updated.matches = before[i].matches + 1;
            let record = self.file.players.entry(id.clone()).or_default();
            record.name = name.clone();
            record.ratings.insert(queue.to_string(), updated);
        }
        self.dirty = true;
    }

    /// Players with a rating in `queue`, best first (ties by player_id for a stable order).
    pub fn ranking(&self, queue: &str) -> Vec<(&String, &PlayerRecord, Rating)> {
        let mut rows: Vec<_> =
            self.file.players.iter().filter_map(|(id, p)| p.ratings.get(queue).map(|r| (id, p, *r))).collect();
        rows.sort_by(|a, b| b.2.rating.total_cmp(&a.2.rating).then_with(|| a.0.cmp(b.0)));
        rows
    }
}

/// Writes a snapshot atomically (temporary file, then rename). Blocking: run it off the async workers.
pub fn write_snapshot(path: &std::path::Path, file: &RatingFile) -> std::io::Result<()> {
    let tmp = path.with_extension("json.tmp");
    std::fs::write(&tmp, serde_json::to_vec_pretty(file)?)?;
    std::fs::rename(tmp, path)
}

fn g(phi: f64) -> f64 {
    1.0 / (1.0 + 3.0 * phi * phi / (std::f64::consts::PI * std::f64::consts::PI)).sqrt()
}

/// One Glicko-2 rating period (Glickman, "Example of the Glicko-2 system").
pub fn glicko2(player: Rating, games: &[(Rating, f64)]) -> Rating {
    let mu = (player.rating - START_RATING) / SCALE;
    let phi = player.deviation / SCALE;
    let sigma = player.volatility;
    if games.is_empty() {
        let phi_star = (phi * phi + sigma * sigma).sqrt();
        return Rating { deviation: phi_star * SCALE, ..player };
    }
    let mut v_inv = 0.0;
    let mut sum = 0.0;
    for (opp, s) in games {
        let mu_j = (opp.rating - START_RATING) / SCALE;
        let g_j = g(opp.deviation / SCALE);
        let e = 1.0 / (1.0 + (-g_j * (mu - mu_j)).exp());
        v_inv += g_j * g_j * e * (1.0 - e);
        sum += g_j * (s - e);
    }
    let v = 1.0 / v_inv;
    let delta = v * sum;
    let a = (sigma * sigma).ln();
    let f = |x: f64| {
        let ex = x.exp();
        ex * (delta * delta - phi * phi - v - ex) / (2.0 * (phi * phi + v + ex).powi(2)) - (x - a) / (TAU * TAU)
    };
    let mut big_a = a;
    let mut big_b = if delta * delta > phi * phi + v {
        (delta * delta - phi * phi - v).ln()
    } else {
        let mut k = 1.0;
        while f(a - k * TAU) < 0.0 {
            k += 1.0;
        }
        a - k * TAU
    };
    let mut f_a = f(big_a);
    let mut f_b = f(big_b);
    for _ in 0..100 {
        if (big_b - big_a).abs() <= EPSILON {
            break;
        }
        let c = big_a + (big_a - big_b) * f_a / (f_b - f_a);
        let f_c = f(c);
        if f_c * f_b <= 0.0 {
            big_a = big_b;
            f_a = f_b;
        } else {
            f_a /= 2.0;
        }
        big_b = c;
        f_b = f_c;
    }
    let sigma_new = (big_a / 2.0).exp();
    let phi_star = (phi * phi + sigma_new * sigma_new).sqrt();
    let phi_new = 1.0 / (1.0 / (phi_star * phi_star) + 1.0 / v).sqrt();
    let mu_new = mu + phi_new * phi_new * sum;
    Rating {
        rating: mu_new * SCALE + START_RATING,
        deviation: phi_new * SCALE,
        volatility: sigma_new,
        matches: player.matches,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn places_rate_every_pair_the_better_place_winning_and_equal_places_drawing() {
        let mut r = Ratings { path: PathBuf::new(), file: RatingFile::default(), dirty: false };
        let p = |id: &str, place| (id.to_string(), id.to_uppercase(), place);
        r.rate_match("q", &[p("a", 1), p("b", 2), p("c", 2)]);
        let (a, b, c) = (r.get("a", "q"), r.get("b", "q"), r.get("c", "q"));
        assert!(a.rating > START_RATING, "first beats both");
        assert!(b.rating < START_RATING && (b.rating - c.rating).abs() < 1e-9, "a tie between b and c");
        assert_eq!(a.matches, 1);
        // Two players: the same numbers as one win in Glickman's example.
        let mut two = Ratings { path: PathBuf::new(), file: RatingFile::default(), dirty: false };
        two.rate_match("q", &[p("x", 2), p("y", 1)]);
        assert!((two.get("y", "q").rating - 1662.3).abs() < 0.1);
        assert!((two.get("x", "q").rating - 1337.7).abs() < 0.1);
    }

    #[test]
    fn glickman_worked_example() {
        let r = |rating, deviation| Rating { rating, deviation, volatility: 0.06, matches: 0 };
        let out =
            glicko2(r(1500.0, 200.0), &[(r(1400.0, 30.0), 1.0), (r(1550.0, 100.0), 0.0), (r(1700.0, 300.0), 0.0)]);
        assert!((out.rating - 1464.06).abs() < 0.01, "{}", out.rating);
        assert!((out.deviation - 151.52).abs() < 0.01, "{}", out.deviation);
        assert!((out.volatility - 0.05999).abs() < 0.0001, "{}", out.volatility);
    }
}
