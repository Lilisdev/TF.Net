//! Lobby model (§5.1): seats, device handles, revisions and the JSON every member receives.

use crate::hub::SessionId;
use serde_json::{json, Value};

#[derive(Clone, Debug)]
pub enum Seat {
    Empty,
    Human {
        sid: SessionId,
        player_id: Option<String>,
        name: String,
        local: u8,
        choice: Option<Value>,
        ready: bool,
    },
    Bot {
        /// None: run by the server (§5.4); Some: run by that device.
        sid: Option<SessionId>,
        bot: String,
        name: String,
        choice: Option<Value>,
        ready: bool,
    },
}

impl Seat {
    /// The device that sends this seat's inputs; None for empty and server-run seats.
    pub fn device(&self) -> Option<SessionId> {
        match self {
            Seat::Human { sid, .. } => Some(*sid),
            Seat::Bot { sid, .. } => *sid,
            Seat::Empty => None,
        }
    }

    pub fn is_server_bot(&self) -> bool {
        matches!(self, Seat::Bot { sid: None, .. })
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Host {
    Device(SessionId),
    Server,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Phase {
    Open,
    /// `match.prepare` sent; waiting for every `match.ready`.
    Preparing(String),
    Playing(String),
}

#[derive(Clone, Debug)]
pub struct Lobby {
    pub id: String,
    pub revision: u32,
    pub host: Host,
    pub public: bool,
    pub code: Option<String>,
    pub rules: Value,
    pub rules_hash: String,
    pub seats: Vec<Seat>,
    /// Member devices and their lobby-local handle number (`d<n>`).
    pub devices: Vec<(SessionId, u32)>,
    pub next_handle: u32,
    pub spectators: Vec<SessionId>,
    pub game: crate::hub::GameTriple,
    /// Queue this lobby came from (§6), if any.
    pub queue: Option<String>,
    pub phase: Phase,
}

impl Lobby {
    pub fn handle(&self, sid: SessionId) -> Option<String> {
        self.devices.iter().find(|(s, _)| *s == sid).map(|(_, n)| format!("d{n}"))
    }

    pub fn add_device(&mut self, sid: SessionId) {
        if !self.devices.iter().any(|(s, _)| *s == sid) {
            self.next_handle += 1;
            self.devices.push((sid, self.next_handle));
        }
    }

    pub fn seats_of(&self, sid: SessionId) -> Vec<usize> {
        (0..self.seats.len()).filter(|i| self.seats[*i].device() == Some(sid)).collect()
    }

    pub fn has_human_seat(&self, sid: SessionId) -> bool {
        self.seats.iter().any(|s| matches!(s, Seat::Human { sid: d, .. } if *d == sid))
    }

    pub fn empty_seats(&self) -> Vec<usize> {
        (0..self.seats.len()).filter(|i| matches!(self.seats[*i], Seat::Empty)).collect()
    }

    pub fn seats_used(&self) -> usize {
        self.seats.iter().filter(|s| !matches!(s, Seat::Empty)).count()
    }

    pub fn is_host(&self, sid: SessionId) -> bool {
        self.host == Host::Device(sid)
    }

    /// Everyone who receives `lobby.state`: member devices, then spectators.
    pub fn audience(&self) -> Vec<SessionId> {
        self.devices.iter().map(|(s, _)| *s).chain(self.spectators.iter().copied()).collect()
    }

    pub fn bump(&mut self) {
        self.revision = self.revision.wrapping_add(1);
    }

    pub fn seat_json(&self, index: usize) -> Value {
        let handle = |sid: SessionId| self.handle(sid).unwrap_or_else(|| "d0".into());
        match &self.seats[index] {
            Seat::Empty => json!({ "seat": index, "kind": "empty" }),
            Seat::Human { sid, player_id, name, local, choice, ready } => {
                let mut v = json!({ "seat": index, "kind": "human", "device": handle(*sid), "name": name,
                                    "local": local, "ready": ready });
                if let Some(p) = player_id {
                    v["player_id"] = json!(p);
                }
                if let Some(c) = choice {
                    v["choice"] = c.clone();
                }
                v
            }
            Seat::Bot { sid, bot, name, choice, ready } => {
                let device = sid.map(handle).unwrap_or_else(|| "server".into());
                let mut v = json!({ "seat": index, "kind": "bot", "device": device, "bot": bot, "name": name,
                                    "ready": ready });
                if let Some(c) = choice {
                    v["choice"] = c.clone();
                }
                v
            }
        }
    }

    pub fn seats_json(&self) -> Vec<Value> {
        (0..self.seats.len()).map(|i| self.seat_json(i)).collect()
    }

    pub fn state_json(&self) -> Value {
        let host = match self.host {
            Host::Server => "server".to_string(),
            Host::Device(sid) => self.handle(sid).unwrap_or_else(|| "server".into()),
        };
        json!({
            "type": "lobby.state", "lobby": self.id, "revision": self.revision, "host": host,
            "visibility": if self.public { "public" } else { "private" }, "code": self.code,
            "rules": self.rules, "rules_hash": self.rules_hash, "seats": self.seats_json(),
            "spectators": self.spectators.len(),
        })
    }

    /// The `lobby.list` summary: never devices or player IDs (§5.3).
    pub fn summary_json(&self) -> Value {
        let name = self
            .seats
            .iter()
            .find_map(|s| match s {
                Seat::Human { sid, name, .. } if self.host == Host::Device(*sid) => Some(name.clone()),
                _ => None,
            })
            .unwrap_or_else(|| "LOBBY".into());
        json!({ "lobby": self.id, "name": name, "rules": self.rules, "seats_used": self.seats_used(),
                "seats": self.seats.len(), "spectators": self.spectators.len() })
    }
}
