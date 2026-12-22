//! Which features run, as announced in the capabilities (§3) and enforced on every message.

use crate::config::{Config, IDLE_BOT};
use serde_json::{json, Value};

/// One entry of `features.queues` (§3, §6).
#[derive(Clone, Debug)]
pub struct QueueSpec {
    pub name: String,
    pub game: String,
    pub players: usize,
    pub rated: bool,
    pub input: Value,
}

#[derive(Clone, Debug)]
pub struct Features {
    pub lobbies: bool,
    pub queues: Vec<QueueSpec>,
    pub relay: bool,
    pub turn: bool,
    pub direct: bool,
    pub spectators: usize,
    pub server_bots: Vec<String>,
    pub reports: bool,
    pub leaderboard: bool,
}

impl Features {
    /// `relay_started` is false when the relay socket failed to bind: the feature then reads off.
    /// Queues serve the first game of `--games`; without one there is no game to queue for.
    pub fn resolve(cfg: &Config, relay_started: bool) -> Features {
        let on = |name: &str| !cfg.is_off(name);
        let mut queues = Vec::new();
        if let (true, Some(game)) = (on("queues"), cfg.games.first()) {
            let spec = |name: &str, rated: bool| QueueSpec {
                name: name.to_string(),
                game: game.id.clone(),
                players: cfg.queue_players,
                rated,
                input: cfg.input.clone(),
            };
            queues.push(spec("casual", false));
            if on("ranked") {
                queues.push(spec("ranked", true));
            }
        }
        Features {
            lobbies: on("lobbies"),
            queues,
            relay: on("relay") && relay_started,
            turn: on("turn") && cfg.turn_secret.is_some() && !cfg.turn_urls.is_empty(),
            direct: on("direct"),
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

    pub fn queue(&self, name: &str) -> Option<&QueueSpec> {
        self.queues.iter().find(|q| q.name == name)
    }

    /// Whether a protocol feature name (§4.1) is on.
    pub fn is_on(&self, name: &str) -> bool {
        match name {
            "lobbies" => self.lobbies,
            "queues" => !self.queues.is_empty(),
            "relay" => self.relay,
            "turn" => self.turn,
            "direct" => self.direct,
            "spectators" => self.spectators > 0,
            "server_bots" => !self.server_bots.is_empty(),
            "reports" => self.reports,
            "leaderboard" => self.leaderboard,
            _ => false,
        }
    }

    /// Feature names that are on, in the order of §4.1, as used in `welcome.features`.
    pub fn names_on(&self) -> Vec<&'static str> {
        PROTOCOL_FEATURES.into_iter().filter(|n| self.is_on(n)).collect()
    }

    pub fn to_json(&self) -> Value {
        let queues: Vec<Value> = self
            .queues
            .iter()
            .map(
                |q| json!({ "name": q.name, "game": q.game, "players": q.players, "rated": q.rated, "input": q.input }),
            )
            .collect();
        let mut v = json!({
            "lobbies": self.lobbies,
            "queues": queues,
            "relay": self.relay,
            "turn": self.turn,
            "direct": self.direct,
            "spectators": self.spectators,
            "server_bots": self.server_bots,
            "reports": self.reports,
            "leaderboard": self.leaderboard,
        });
        if self.leaderboard || self.queues.iter().any(|q| q.rated) {
            v["rating"] = json!("glicko2");
        }
        v
    }
}

/// The feature names of `hello.features` (§4.1).
pub const PROTOCOL_FEATURES: [&str; 9] =
    ["lobbies", "queues", "relay", "turn", "direct", "spectators", "server_bots", "reports", "leaderboard"];
