//! Which features run, as announced in the capabilities (§3) and enforced on every message.

use crate::config::{Config, IDLE_BOT};
use serde_json::{json, Value};

#[derive(Clone, Debug)]
pub struct Features {
    pub lobbies: bool,
    pub queues: Vec<String>,
    pub ranked: bool,
    pub relay: bool,
    pub turn: bool,
    pub spectators: usize,
    pub server_bots: Vec<String>,
    pub reports: bool,
    pub leaderboard: bool,
}

impl Features {
    /// `relay_started` is false when the relay socket failed to bind: the feature then reads off.
    pub fn resolve(cfg: &Config, relay_started: bool) -> Features {
        let on = |name: &str| !cfg.is_off(name);
        let mut queues = Vec::new();
        if on("queues") {
            queues.push("casual".to_string());
            if on("ranked") {
                queues.push("ranked".to_string());
            }
        }
        Features {
            lobbies: on("lobbies"),
            ranked: queues.iter().any(|q| q == "ranked"),
            queues,
            relay: on("relay") && relay_started,
            turn: on("turn") && cfg.turn_secret.is_some() && !cfg.turn_urls.is_empty(),
            spectators: if on("spectators") { cfg.limits.spectators } else { 0 },
            server_bots: if on("server_bots") && on("relay") && relay_started {
                vec![IDLE_BOT.to_string()]
            } else {
                Vec::new()
            },
            reports: on("reports"),
            leaderboard: on("leaderboard"),
        }
    }

    /// Feature names that are on, as used in `welcome.features`.
    pub fn names_on(&self) -> Vec<&'static str> {
        let mut names = Vec::new();
        let flags: [(&'static str, bool); 9] = [
            ("lobbies", self.lobbies),
            ("queues", !self.queues.is_empty()),
            ("ranked", self.ranked),
            ("relay", self.relay),
            ("turn", self.turn),
            ("spectators", self.spectators > 0),
            ("server_bots", !self.server_bots.is_empty()),
            ("reports", self.reports),
            ("leaderboard", self.leaderboard),
        ];
        for (name, on) in flags {
            if on {
                names.push(name);
            }
        }
        names
    }

    pub fn to_json(&self) -> Value {
        let mut v = json!({
            "lobbies": self.lobbies,
            "queues": self.queues,
            "relay": self.relay,
            "turn": self.turn,
            "spectators": self.spectators,
            "server_bots": self.server_bots,
            "reports": self.reports,
            "leaderboard": self.leaderboard,
        });
        if self.leaderboard || self.ranked {
            v["rating"] = json!("glicko2");
        }
        v
    }
}
