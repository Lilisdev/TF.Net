//! Lobby messages (§5): create, list, join, spectate, leave, update, seats and bots.

use crate::canonical::canonical;
use crate::hub::{GameTriple, Hub, Req, SessionId, Shared};
use crate::ids;
use crate::lobby::{Host, Lobby, Phase, Seat};
use crate::proto::{bad, fail, valid_name, Code, Fail, Fields};
use serde_json::{json, Value};
use std::time::{Duration, Instant};

/// Joining with a code: 5 tries per minute (§12).
const CODE_TRIES: u64 = 5;
const CODE_PERIOD: Duration = Duration::from_secs(60);
/// `lobby.list` and `leaderboard.get`: 1 per 2 s (§12).
pub const LIST_PERIOD: Duration = Duration::from_secs(2);

/// One local player asking for a seat (§5.2).
#[derive(Clone, Debug)]
pub struct LocalPlayer {
    pub local: u8,
    pub player_id: Option<String>,
    pub name: String,
}

pub fn rules_hash(rules: &Value) -> Result<String, Fail> {
    let bytes = canonical(rules).map_err(|_| bad("rules cannot be canonicalised (RFC 8785)"))?;
    Ok(ids::b64(&ids::sha256(&[&bytes])))
}

impl Shared {
    /// Reads `players` (§5.2): distinct `local` indexes; a `player_id` must be the session's own proven one.
    pub(crate) fn parse_players(&self, hub: &Hub, sid: SessionId, f: &Fields) -> Result<Vec<LocalPlayer>, Fail> {
        let list = match f.get("players") {
            Some(Value::Array(a)) if !a.is_empty() && a.len() <= 16 => a,
            _ => return Err(bad("players must list 1 to 16 local players")),
        };
        if list.len() > self.cfg.limits.local_players {
            return Err(bad("more local players than limits.local_players"));
        }
        let session = hub.session(sid)?;
        let base = session.player.as_ref().map(|p| p.name.clone()).unwrap_or_else(|| "PLAYER".into());
        let mut out: Vec<LocalPlayer> = Vec::new();
        for item in list {
            let p = Fields(item.as_object().ok_or_else(|| bad("each player is an object"))?);
            let local = p.uint("local", 15)? as u8;
            if out.iter().any(|o| o.local == local) {
                return Err(bad("local indexes must be distinct"));
            }
            let player_id = match p.opt_str("player_id", 32)? {
                None => None,
                Some(pid) => {
                    let own = session.player.as_ref().map(|p| p.player_id.as_str());
                    if own != Some(pid) || out.iter().any(|o| o.player_id.is_some()) {
                        return fail(Code::NotAllowed, "player_id must be this session's identified player");
                    }
                    Some(pid.to_string())
                }
            };
            let name = match p.opt_str("name", 16)? {
                Some(n) if valid_name(n) => n.to_string(),
                Some(_) => return Err(bad("name must be 1 to 16 printable characters")),
                None if player_id.is_some() => base.clone(),
                None => guest_name(&base, local),
            };
            out.push(LocalPlayer { local, player_id, name });
        }
        Ok(out)
    }

    pub(crate) fn lobby_create(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let public = parse_visibility(f)?.ok_or_else(|| bad("visibility is public or private"))?;
        let seat_count = f.uint("seats", 64)? as usize;
        if seat_count == 0 || seat_count > self.cfg.limits.seats {
            return Err(bad("seats must be between 1 and limits.seats"));
        }
        let rules = f.get("rules").cloned().ok_or_else(|| bad("rules is required"))?;
        let rules_hash = rules_hash(&rules)?;
        let players = self.parse_players(hub, req.sid, f)?;
        if players.len() > seat_count {
            return fail(Code::LobbyFull, "more players than seats");
        }
        let session = hub.session(req.sid)?;
        if session.lobby.is_some() || session.queued {
            return fail(Code::WrongState, "already in a lobby or queue");
        }
        let mut lobby = Lobby {
            id: ids::uid(),
            revision: 1,
            host: Host::Device(req.sid),
            public,
            code: (!public).then(ids::lobby_code),
            rules,
            rules_hash,
            seats: vec![Seat::Empty; seat_count],
            devices: Vec::new(),
            next_handle: 0,
            spectators: Vec::new(),
            game: session.game.clone(),
            queue: None,
            phase: Phase::Open,
        };
        lobby.add_device(req.sid);
        seat_players(&mut lobby, req.sid, &players);
        let id = lobby.id.clone();
        hub.lobbies.insert(id.clone(), lobby);
        hub.sessions.get_mut(&req.sid).expect("checked").lobby = Some(id.clone());
        tracing::debug!(session = req.sid, "lobby created");
        self.broadcast_lobby(hub, &id, Some(req));
        Ok(())
    }

    pub(crate) fn lobby_list(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let game_filter = f.opt_str("game", 64)?;
        let now = Instant::now();
        let session = hub.sessions.get_mut(&req.sid).ok_or_else(|| bad("no session"))?;
        if !session.list_window.hit(now, LIST_PERIOD, 1, 1) {
            return fail(Code::RateLimited, "lobby.list: 1 per 2 s");
        }
        let game = session.game.clone();
        let mut lobbies: Vec<&Lobby> = hub
            .lobbies
            .values()
            .filter(|l| l.public && l.game == game && game_filter.is_none_or(|g| g == l.game.id))
            .collect();
        lobbies.sort_by(|a, b| a.id.cmp(&b.id));
        let summaries: Vec<Value> = lobbies.iter().take(200).map(|l| l.summary_json()).collect();
        hub.reply(req, json!({ "type": "lobby.list.result", "lobbies": summaries }));
        Ok(())
    }

    /// Finds a lobby the session may enter and checks its code, counting tries per session and per prefix.
    fn enter_check(&self, hub: &mut Hub, sid: SessionId, f: &Fields) -> Result<String, Fail> {
        let lobby_id = f.uid("lobby")?.to_string();
        let code = f.opt_str("code", 16)?;
        let session = hub.session(sid)?;
        if session.lobby.is_some() || session.queued {
            return fail(Code::WrongState, "already in a lobby or queue");
        }
        let game = session.game.clone();
        let prefix = session.prefix;
        let lobby = hub.lobbies.get(&lobby_id).filter(|l| l.game == game);
        let Some(lobby) = lobby else { return fail(Code::NotFound, "no such lobby") };
        if lobby.public {
            return Ok(lobby_id);
        }
        let expected = lobby.code.clone();
        let now = Instant::now();
        let s = hub.sessions.get_mut(&sid).expect("checked");
        let session_ok = s.code_window.hit(now, CODE_PERIOD, 1, CODE_TRIES);
        let per_prefix = hub.code_tries_by_prefix.entry(prefix).or_insert_with(|| crate::limits::Window::new(now));
        // Every session of one address prefix shares a larger budget.
        let prefix_ok = per_prefix.hit(now, CODE_PERIOD, 1, CODE_TRIES * 10);
        if !session_ok || !prefix_ok {
            return fail(Code::RateLimited, "joining with a code: 5 tries per minute");
        }
        match (expected, code) {
            (Some(e), Some(c)) if constant_time_eq(e.as_bytes(), c.as_bytes()) => Ok(lobby_id),
            _ => fail(Code::WrongCode, "wrong or missing code"),
        }
    }

    pub(crate) fn lobby_join(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let players = self.parse_players(hub, req.sid, f)?;
        let id = self.enter_check(hub, req.sid, f)?;
        let lobby = hub.lobbies.get_mut(&id).expect("enter_check found it");
        if lobby.phase != Phase::Open || lobby.queue.is_some() {
            return fail(Code::WrongState, "the lobby is not open for joining");
        }
        if lobby.empty_seats().len() < players.len() {
            return fail(Code::LobbyFull, "not enough free seats");
        }
        lobby.add_device(req.sid);
        seat_players(lobby, req.sid, &players);
        lobby.bump();
        hub.sessions.get_mut(&req.sid).expect("checked").lobby = Some(id.clone());
        self.broadcast_lobby(hub, &id, Some(req));
        Ok(())
    }

    pub(crate) fn lobby_spectate(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let id = self.enter_check(hub, req.sid, f)?;
        let lobby = hub.lobbies.get_mut(&id).expect("enter_check found it");
        if lobby.spectators.len() >= self.features.spectators {
            return fail(Code::LobbyFull, "no spectator place left");
        }
        lobby.spectators.push(req.sid);
        lobby.bump();
        hub.sessions.get_mut(&req.sid).expect("checked").lobby = Some(id.clone());
        self.broadcast_lobby(hub, &id, Some(req));
        self.spectator_joined(hub, req.sid, &id);
        Ok(())
    }

    pub(crate) fn lobby_leave(&self, hub: &mut Hub, req: Req) -> Result<(), Fail> {
        if hub.session(req.sid)?.lobby.is_none() {
            return fail(Code::WrongState, "not in a lobby");
        }
        let before = hub.session(req.sid)?.lobby.as_ref().and_then(|id| hub.lobbies.get(id)).cloned();
        let last = self.leave_lobby(hub, req.sid).or_else(|| {
            // The lobby closed while this device left: answer with its last, empty state.
            let mut lobby = before?;
            lobby.seats.iter_mut().for_each(|s| *s = Seat::Empty);
            lobby.devices.clear();
            lobby.spectators.clear();
            lobby.bump();
            Some(lobby.state_json())
        });
        if let Some(last) = last {
            hub.reply(req, last);
        }
        Ok(())
    }

    /// Removes a device (or spectator) from its lobby and tells the others. Returns the `lobby.state`
    /// the leaver gets last: it no longer appears in it (the protocol has no "left" message).
    pub(crate) fn leave_lobby(&self, hub: &mut Hub, sid: SessionId) -> Option<Value> {
        let id = hub.sessions.get_mut(&sid).and_then(|s| s.lobby.take())?;
        let lobby = hub.lobbies.get_mut(&id)?;
        if let Some(pos) = lobby.spectators.iter().position(|s| *s == sid) {
            lobby.spectators.remove(pos);
            lobby.bump();
            self.broadcast_lobby(hub, &id, None);
            return hub.lobbies.get(&id).map(Lobby::state_json);
        }
        self.device_left_match(hub, &id, sid);
        let lobby = hub.lobbies.get_mut(&id)?;
        let frozen = lobby.phase != Phase::Open;
        if !frozen {
            for seat in lobby.seats.iter_mut() {
                if seat.device() == Some(sid) {
                    *seat = Seat::Empty;
                }
            }
            lobby.devices.retain(|(s, _)| *s != sid);
        }
        if lobby.is_host(sid) {
            let next = lobby.devices.iter().map(|(s, _)| *s).find(|s| *s != sid && lobby.has_human_seat(*s));
            match next {
                Some(next) => lobby.host = Host::Device(next),
                None if !frozen => return Some(self.close_lobby(hub, &id)),
                None => {}
            }
        }
        let lobby = hub.lobbies.get_mut(&id)?;
        if !frozen && !lobby.devices.iter().any(|(d, _)| lobby.has_human_seat(*d)) {
            return Some(self.close_lobby(hub, &id));
        }
        lobby.bump();
        self.broadcast_lobby(hub, &id, None);
        hub.lobbies.get(&id).map(Lobby::state_json)
    }

    /// Deletes a lobby. Whoever is still attached gets a last `lobby.state` with every seat empty
    /// (the protocol has no "closed" message); the same state is returned.
    pub(crate) fn close_lobby(&self, hub: &mut Hub, id: &str) -> Value {
        let mut lobby = hub.lobbies.remove(id).expect("close_lobby is called on an existing lobby");
        let audience = lobby.audience();
        lobby.seats.iter_mut().for_each(|s| *s = Seat::Empty);
        lobby.devices.clear();
        lobby.spectators.clear();
        lobby.bump();
        let last = lobby.state_json();
        for sid in audience {
            if let Some(s) = hub.sessions.get_mut(&sid) {
                if s.lobby.as_deref() == Some(id) {
                    s.lobby = None;
                    hub.send(sid, last.clone());
                }
            }
        }
        last
    }

    pub(crate) fn lobby_update(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let revision = f.uint("revision", u32::MAX as u64)? as u32;
        let rules = f.get("rules").cloned();
        let new_hash = rules.as_ref().map(rules_hash).transpose()?;
        let public = parse_visibility(f)?;
        let seat_count = f.opt_uint("seats", 64)?.map(|n| n as usize);
        if seat_count.is_some_and(|n| n == 0 || n > self.cfg.limits.seats) {
            return Err(bad("seats must be between 1 and limits.seats"));
        }
        let (id, lobby) = self.own_lobby(hub, req.sid)?;
        if !lobby.is_host(req.sid) {
            return fail(Code::NotAllowed, "only the host changes the lobby");
        }
        if lobby.phase != Phase::Open {
            return fail(Code::WrongState, "the lobby is frozen during a match");
        }
        if revision != lobby.revision {
            return fail(Code::StaleRevision, "the lobby changed since that revision");
        }
        if let Some(n) = seat_count {
            if lobby.seats.iter().skip(n).any(|s| !matches!(s, Seat::Empty)) {
                return fail(Code::WrongState, "kick the seats above the new count first");
            }
        }
        let lobby = hub.lobbies.get_mut(&id).expect("own_lobby found it");
        if let (Some(rules), Some(hash)) = (rules, new_hash) {
            if hash != lobby.rules_hash {
                lobby.rules = rules;
                lobby.rules_hash = hash;
                for seat in lobby.seats.iter_mut() {
                    match seat {
                        Seat::Human { ready, .. } | Seat::Bot { sid: Some(_), ready, .. } => *ready = false,
                        _ => {}
                    }
                }
            }
        }
        if let Some(public) = public {
            if public != lobby.public {
                lobby.public = public;
                lobby.code = (!public).then(ids::lobby_code);
            }
        }
        if let Some(n) = seat_count {
            lobby.seats.resize(n, Seat::Empty);
        }
        lobby.bump();
        self.broadcast_lobby(hub, &id, Some(req));
        Ok(())
    }

    pub(crate) fn seat_update(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let index = f.uint("seat", 63)? as usize;
        let choice = f.get("choice").cloned();
        let new_ready = f.opt_bool("ready")?;
        let new_name = match f.opt_str("name", 16)? {
            Some(n) if !valid_name(n) => return Err(bad("name must be 1 to 16 printable characters")),
            n => n.map(str::to_string),
        };
        if let Some(c) = &choice {
            canonical(c).map_err(|_| bad("choice cannot be canonicalised (RFC 8785)"))?;
        }
        let (id, lobby) = self.own_lobby(hub, req.sid)?;
        let seat = lobby.seats.get(index).ok_or(Fail { code: Code::NotFound, message: "no such seat" })?;
        if seat.device() != Some(req.sid) {
            return fail(Code::NotAllowed, "only the seat's device changes it");
        }
        if lobby.phase != Phase::Open {
            return fail(Code::WrongState, "the lobby is frozen during a match");
        }
        let lobby = hub.lobbies.get_mut(&id).expect("own_lobby found it");
        match &mut lobby.seats[index] {
            Seat::Human { choice: c, ready: r, name: n, .. } | Seat::Bot { choice: c, ready: r, name: n, .. } => {
                if choice.is_some() {
                    *c = choice;
                }
                if let Some(v) = new_ready {
                    *r = v;
                }
                if let Some(v) = new_name {
                    *n = v;
                }
            }
            Seat::Empty => unreachable!("an empty seat has no device"),
        }
        lobby.bump();
        self.broadcast_lobby(hub, &id, Some(req));
        Ok(())
    }

    pub(crate) fn seat_bot(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let index = f.uint("seat", 63)? as usize;
        let bot = f.str("bot", 64)?.to_string();
        let on_server = match f.str("where", 6)? {
            "server" => true,
            "device" => false,
            _ => return Err(bad("where is server or device")),
        };
        if on_server && self.features.server_bots.is_empty() {
            return fail(Code::FeatureOff, "server bots are off on this server");
        }
        if bot.is_empty() || bot.chars().any(char::is_control) {
            return Err(bad("bot must be a printable name"));
        }
        let (id, lobby) = self.own_lobby(hub, req.sid)?;
        if !lobby.is_host(req.sid) {
            return fail(Code::NotAllowed, "only the host places bots");
        }
        let seat = lobby.seats.get(index).ok_or(Fail { code: Code::NotFound, message: "no such seat" })?;
        if lobby.phase != Phase::Open {
            return fail(Code::WrongState, "the lobby is frozen during a match");
        }
        if matches!(seat, Seat::Human { .. }) {
            return fail(Code::WrongState, "the seat holds a human; kick it first");
        }
        if on_server && !self.features.server_bots.contains(&bot) {
            return fail(Code::NotFound, "this server does not run that bot");
        }
        let lobby = hub.lobbies.get_mut(&id).expect("own_lobby found it");
        lobby.seats[index] = Seat::Bot {
            sid: (!on_server).then_some(req.sid),
            bot,
            name: "BOT".into(),
            choice: None,
            ready: on_server,
        };
        lobby.bump();
        self.broadcast_lobby(hub, &id, Some(req));
        Ok(())
    }

    pub(crate) fn seat_kick(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let index = f.uint("seat", 63)? as usize;
        let (id, lobby) = self.own_lobby(hub, req.sid)?;
        if !lobby.is_host(req.sid) {
            return fail(Code::NotAllowed, "only the host kicks");
        }
        let seat = lobby.seats.get(index).ok_or(Fail { code: Code::NotFound, message: "no such seat" })?;
        if lobby.phase != Phase::Open {
            return fail(Code::WrongState, "the lobby is frozen during a match");
        }
        let owner = match seat {
            Seat::Empty => return fail(Code::WrongState, "the seat is already empty"),
            Seat::Human { sid, .. } => Some(*sid),
            Seat::Bot { .. } => None,
        };
        if owner == Some(req.sid) && lobby.seats.iter().filter(|s| matches!(s, Seat::Human { sid, .. } if *sid == req.sid)).count() == 1 {
            return fail(Code::WrongState, "the host keeps one seat; use lobby.leave");
        }
        let lobby = hub.lobbies.get_mut(&id).expect("own_lobby found it");
        lobby.seats[index] = Seat::Empty;
        let mut removed = None;
        if let Some(owner) = owner.filter(|o| *o != req.sid) {
            if !lobby.has_human_seat(owner) {
                for seat in lobby.seats.iter_mut() {
                    if seat.device() == Some(owner) {
                        *seat = Seat::Empty;
                    }
                }
                lobby.devices.retain(|(s, _)| *s != owner);
                removed = Some(owner);
            }
        }
        lobby.bump();
        if let Some(owner) = removed {
            let state = lobby.state_json();
            hub.send(owner, state);
            if let Some(s) = hub.sessions.get_mut(&owner) {
                s.lobby = None;
            }
        }
        self.broadcast_lobby(hub, &id, Some(req));
        Ok(())
    }

    /// The session's lobby as a member device (not a spectator).
    pub(crate) fn own_lobby<'h>(&self, hub: &'h Hub, sid: SessionId) -> Result<(String, &'h Lobby), Fail> {
        let id = hub.session(sid)?.lobby.clone().ok_or(Fail { code: Code::WrongState, message: "not in a lobby" })?;
        let lobby = hub.lobbies.get(&id).ok_or(Fail { code: Code::WrongState, message: "not in a lobby" })?;
        if lobby.spectators.contains(&sid) {
            return fail(Code::NotAllowed, "spectators change nothing");
        }
        Ok((id, lobby))
    }

    /// Sends the full `lobby.state` to every member; the requester's copy carries `re`.
    pub(crate) fn broadcast_lobby(&self, hub: &mut Hub, id: &str, req: Option<Req>) {
        let Some(lobby) = hub.lobbies.get(id) else { return };
        let state = lobby.state_json();
        let audience = lobby.audience();
        for sid in audience {
            match req {
                Some(r) if r.sid == sid => hub.reply(r, state.clone()),
                _ => hub.send(sid, state.clone()),
            }
        }
    }

    /// Creates a lobby hosted by the server for a queue match (§6).
    pub(crate) fn queue_lobby(&self, hub: &mut Hub, queue: &str, game: GameTriple, entries: &[(SessionId, Vec<LocalPlayer>)], rules: Value, rules_hash: String) -> String {
        let seats: usize = entries.iter().map(|(_, p)| p.len()).sum();
        let mut lobby = Lobby {
            id: ids::uid(),
            revision: 1,
            host: Host::Server,
            public: false,
            code: None,
            rules,
            rules_hash,
            seats: vec![Seat::Empty; seats],
            devices: Vec::new(),
            next_handle: 0,
            spectators: Vec::new(),
            game,
            queue: Some(queue.to_string()),
            phase: Phase::Open,
        };
        for (sid, players) in entries {
            lobby.add_device(*sid);
            seat_players(&mut lobby, *sid, players);
        }
        for seat in lobby.seats.iter_mut() {
            if let Seat::Human { ready, .. } = seat {
                *ready = true;
            }
        }
        let id = lobby.id.clone();
        hub.lobbies.insert(id.clone(), lobby);
        for (sid, _) in entries {
            if let Some(s) = hub.sessions.get_mut(sid) {
                s.lobby = Some(id.clone());
                s.queued = false;
            }
        }
        id
    }
}

fn parse_visibility(f: &Fields) -> Result<Option<bool>, Fail> {
    match f.opt_str("visibility", 7)? {
        None => Ok(None),
        Some("public") => Ok(Some(true)),
        Some("private") => Ok(Some(false)),
        Some(_) => Err(bad("visibility is public or private")),
    }
}

/// A guest is shown as the device's name plus its local index (§5.2), within 16 characters.
fn guest_name(base: &str, local: u8) -> String {
    let suffix = format!("+{local}");
    let keep = 16 - suffix.chars().count();
    let mut name: String = base.chars().take(keep).collect();
    name.push_str(&suffix);
    name
}

/// Puts each local player on the lowest free seat. The caller checked there are enough.
fn seat_players(lobby: &mut Lobby, sid: SessionId, players: &[LocalPlayer]) {
    let mut free = lobby.empty_seats().into_iter();
    for p in players {
        let index = free.next().expect("caller checked free seats");
        lobby.seats[index] = Seat::Human {
            sid,
            player_id: p.player_id.clone(),
            name: p.name.clone(),
            local: p.local,
            choice: None,
            ready: false,
        };
    }
}

fn constant_time_eq(a: &[u8], b: &[u8]) -> bool {
    a.len() == b.len() && a.iter().zip(b).fold(0u8, |acc, (x, y)| acc | (x ^ y)) == 0
}
