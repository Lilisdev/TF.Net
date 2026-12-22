//! Lobby messages (§5): create, list, join, spectate, leave, update, seats and bots.

use crate::canonical::canonical;
use crate::hub::{GameTriple, Hub, Req, SessionId, Shared};
use crate::ids;
use crate::limits::Window;
use crate::lobby::{Host, Lobby, Phase, Seat};
use crate::proto::{bad, fail, valid_name, Code, Fail, Fields};
use serde_json::{json, Value};
use std::time::{Duration, Instant};

/// Joining with a code (§12): 5 tries per minute per session, 20 per lobby, and a much higher ceiling
/// per address prefix so that one school or carrier NAT is not locked out by a single user.
/// See NOTES.md, "Limits".
const CODE_TRIES_PER_SESSION: u64 = 5;
const CODE_TRIES_PER_LOBBY: u64 = 20;
const CODE_TRIES_PER_PREFIX: u64 = 100;
const CODE_PERIOD: Duration = Duration::from_secs(60);
/// `lobby.list` and `leaderboard.get`: 1 per 2 s (§12).
pub const LIST_PERIOD: Duration = Duration::from_secs(2);
/// §9.1: version, type, match_tag, from (7) + first_tick, count (5) + relay header with `to` (21).
const INPUT_OVERHEAD: usize = 7 + 5 + 21;
const MAX_DATAGRAM: usize = 1200;

/// One local player asking for a seat (§5.2).
#[derive(Clone, Debug)]
pub struct LocalPlayer {
    pub local: u8,
    /// The session's proven `player_id` when the player asked for `identified: true`; else a guest.
    pub player_id: Option<String>,
    pub name: String,
}

/// Why a device stops being a member (`lobby.left.reason`, §5.3).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LeftReason {
    Left,
    Kicked,
    Closed,
}

impl LeftReason {
    fn as_str(self) -> &'static str {
        match self {
            LeftReason::Left => "left",
            LeftReason::Kicked => "kicked",
            LeftReason::Closed => "closed",
        }
    }
}

/// `rules_hash` = SHA-256(canonical(rules)); rules that are not hashable JSON (§2) get `bad_rules`.
pub fn rules_hash(rules: &Value) -> Result<String, Fail> {
    let bytes = canonical(rules).map_err(|_| Fail::new(Code::BadRules, "rules are not hashable JSON (§2)"))?;
    Ok(ids::b64(&ids::sha256(&[&bytes])))
}

/// Checks an `input` object (§7, §9.1) for a lobby of `seats` seats and returns it with its known members
/// only. One INPUT for one tick must fit 1200 bytes even when one peer holds every seat.
pub fn check_input(input: &Value, seats: usize) -> Result<Value, Fail> {
    let refuse = |message| Fail::new(Code::BadInput, message);
    let f = Fields(input.as_object().ok_or_else(|| refuse("input is an object"))?);
    let int = |name: &str, min: u64, max: u64| -> Result<u64, Fail> {
        match f.get(name).and_then(Value::as_u64) {
            Some(n) if (min..=max).contains(&n) => Ok(n),
            _ => Err(refuse("an input member is missing or out of range")),
        }
    };
    let mode = match f.get("mode").and_then(Value::as_str) {
        Some(m @ ("rollback" | "lockstep")) => m,
        _ => return Err(refuse("input.mode is rollback or lockstep")),
    };
    let tick_hz = int("tick_hz", 1, 1000)?;
    let input_bytes = int("input_bytes", 1, 64)?;
    let delay = int("delay", 0, 30)?;
    let max_prediction = int("max_prediction", 0, 32)?;
    let state_every = int("state_every", 1, 65535)?;
    if mode == "lockstep" && max_prediction != 0 {
        return Err(refuse("lockstep has max_prediction 0"));
    }
    let neutral = f.get("neutral").and_then(Value::as_str).ok_or_else(|| refuse("input.neutral is required"))?;
    if ids::b64_decode_canonical(neutral).is_none_or(|b| b.len() as u64 != input_bytes) {
        return Err(refuse("input.neutral is input_bytes bytes in base64url"));
    }
    if INPUT_OVERHEAD + seats * input_bytes as usize > MAX_DATAGRAM {
        return Err(refuse("one tick of input does not fit a 1200-byte datagram"));
    }
    Ok(json!({ "mode": mode, "tick_hz": tick_hz, "input_bytes": input_bytes, "neutral": neutral, "delay": delay,
               "max_prediction": max_prediction, "state_every": state_every }))
}

impl Shared {
    /// Reads `players` (§5.2): distinct `local` indexes; at most one `identified: true`, which needs the
    /// session's proven identity; every other local player is a guest.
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
            let player_id = if p.opt_bool("identified")?.unwrap_or(false) {
                let Some(own) = session.player.as_ref() else {
                    return fail(Code::NotAllowed, "identified needs a proven identity (identify first)");
                };
                if out.iter().any(|o| o.player_id.is_some()) {
                    return fail(Code::NotAllowed, "at most one local player is the identified one");
                }
                Some(own.player_id.clone())
            } else {
                None
            };
            let name = match p.opt_str("name", 16)? {
                Some(n) if valid_name(n) => n.to_string(),
                Some(_) => return Err(bad("name must be 1 to 16 characters, no control or format character")),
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
        let input = check_input(f.get("input").ok_or_else(|| bad("input is required"))?, seat_count)?;
        let players = self.parse_players(hub, req.sid, f)?;
        if players.len() > seat_count {
            return fail(Code::LobbyFull, "more players than seats");
        }
        let session = hub.session(req.sid)?;
        let mut lobby = Lobby {
            id: ids::uid(),
            revision: 1,
            host: Host::Device(req.sid),
            public,
            code: (!public).then(ids::lobby_code),
            rules,
            rules_hash,
            input,
            seats: vec![Seat::Empty; seat_count],
            devices: Vec::new(),
            next_handle: 0,
            spectators: Vec::new(),
            game: session.game.clone(),
            queue: None,
            phase: Phase::Open,
            code_tries: Window::new(),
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
            return Err(Fail::rate_limited(
                "lobby.list: 1 per 2 s",
                session.list_window.retry_after_s(now, LIST_PERIOD),
            ));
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

    /// Finds a lobby the session may enter and checks its code, counting tries per session, per lobby
    /// and (as a high ceiling) per address prefix.
    fn enter_check(&self, hub: &mut Hub, sid: SessionId, f: &Fields) -> Result<String, Fail> {
        let lobby_id = f.uid("lobby")?.to_string();
        let code = f.opt_str("code", 16)?;
        let session = hub.session(sid)?;
        let game = session.game.clone();
        let prefix = session.prefix;
        let Some(lobby) = hub.lobbies.get(&lobby_id).filter(|l| l.game == game) else {
            return fail(Code::NotFound, "no such lobby");
        };
        if lobby.public {
            return Ok(lobby_id);
        }
        let now = Instant::now();
        let s = hub.sessions.get_mut(&sid).expect("checked");
        if !s.code_window.hit(now, CODE_PERIOD, 1, CODE_TRIES_PER_SESSION) {
            let wait = s.code_window.retry_after_s(now, CODE_PERIOD);
            return Err(Fail::rate_limited("joining with a code: 5 tries per minute", wait));
        }
        let per_prefix = hub.code_tries_by_prefix.entry(prefix).or_default();
        if !per_prefix.hit(now, CODE_PERIOD, 1, CODE_TRIES_PER_PREFIX) {
            let wait = per_prefix.retry_after_s(now, CODE_PERIOD);
            return Err(Fail::rate_limited("too many code tries from this network", wait));
        }
        let lobby = hub.lobbies.get_mut(&lobby_id).expect("checked");
        if !lobby.code_tries.hit(now, CODE_PERIOD, 1, CODE_TRIES_PER_LOBBY) {
            let wait = lobby.code_tries.retry_after_s(now, CODE_PERIOD);
            return Err(Fail::rate_limited("too many code tries on this lobby", wait));
        }
        match (&lobby.code, code) {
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

    /// `lobby.leave` (§5.3): `ok`, then `lobby.left{reason:"left"}`.
    pub(crate) fn lobby_leave(&self, hub: &mut Hub, req: Req) -> Result<(), Fail> {
        if hub.session(req.sid)?.lobby.is_none() {
            return fail(Code::WrongState, "not in a lobby");
        }
        hub.ok(req);
        self.leave_lobby(hub, req.sid, LeftReason::Left);
        Ok(())
    }

    /// Removes a device (or spectator) from its lobby: it gets `lobby.left{reason}`, the others the new
    /// state. During a match its seats stay frozen until the lobby reopens (§7, §9.2).
    pub(crate) fn leave_lobby(&self, hub: &mut Hub, sid: SessionId, reason: LeftReason) {
        let Some(id) = hub.sessions.get_mut(&sid).and_then(|s| s.lobby.take()) else { return };
        hub.send(sid, json!({ "type": "lobby.left", "lobby": id, "reason": reason.as_str() }));
        let Some(lobby) = hub.lobbies.get_mut(&id) else { return };
        if let Some(pos) = lobby.spectators.iter().position(|s| *s == sid) {
            lobby.spectators.remove(pos);
            lobby.bump();
            self.broadcast_lobby(hub, &id, None);
            return;
        }
        self.device_left_match(hub, &id, sid);
        let Some(lobby) = hub.lobbies.get_mut(&id) else { return };
        if lobby.phase == Phase::Open {
            free_device(lobby, sid);
            if lobby.next_host().is_none() {
                self.close_lobby(hub, &id);
                return;
            }
        }
        if lobby.is_host(sid) {
            // During a match the leaver still holds its frozen seats: hand over among the others.
            let next = lobby
                .devices
                .iter()
                .filter(|(s, _)| *s != sid && lobby.has_human_seat(*s))
                .min_by_key(|(_, n)| *n)
                .map(|(s, _)| *s);
            if let Some(next) = next {
                lobby.host = Host::Device(next);
            }
        }
        lobby.bump();
        self.broadcast_lobby(hub, &id, None);
    }

    /// Deletes a lobby; every member and spectator still in it gets `lobby.left{reason:"closed"}`.
    pub(crate) fn close_lobby(&self, hub: &mut Hub, id: &str) {
        let Some(lobby) = hub.lobbies.remove(id) else { return };
        for sid in lobby.audience() {
            if let Some(s) = hub.sessions.get_mut(&sid) {
                if s.lobby.as_deref() == Some(id) {
                    s.lobby = None;
                    hub.send(sid, json!({ "type": "lobby.left", "lobby": id, "reason": LeftReason::Closed.as_str() }));
                }
            }
        }
        tracing::debug!("lobby closed");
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
        let new_code = match f.get("new_code") {
            None | Some(Value::Null) | Some(Value::Bool(false)) => false,
            Some(Value::Bool(true)) => true,
            Some(_) => return Err(bad("new_code is true")),
        };
        let (id, lobby) = self.own_lobby(hub, req.sid)?;
        if !lobby.is_host(req.sid) {
            return fail(Code::NotAllowed, "only the host changes the lobby");
        }
        if revision != lobby.revision {
            return fail(Code::StaleRevision, "the lobby changed since that revision");
        }
        let seats_after = seat_count.unwrap_or(lobby.seats.len());
        let input = match f.get("input") {
            Some(i) => Some(check_input(i, seats_after)?),
            None => {
                // More seats must still fit the lobby's current input.
                check_input(&lobby.input, seats_after)?;
                None
            }
        };
        if let Some(n) = seat_count {
            if lobby.seats.iter().skip(n).any(|s| !matches!(s, Seat::Empty)) {
                return fail(Code::WrongState, "the lobby shrinks only over empty seats");
            }
        }
        let lobby = hub.lobbies.get_mut(&id).expect("own_lobby found it");
        let mut reset = false;
        if let (Some(rules), Some(hash)) = (rules, new_hash) {
            if hash != lobby.rules_hash {
                lobby.rules = rules;
                lobby.rules_hash = hash;
                reset = true;
            }
        }
        if let Some(input) = input {
            if input != lobby.input {
                lobby.input = input;
                reset = true;
            }
        }
        if let Some(n) = seat_count {
            if n != lobby.seats.len() {
                lobby.seats.resize(n, Seat::Empty);
                reset = true;
            }
        }
        if reset {
            lobby.unready();
        }
        if let Some(public) = public {
            if public != lobby.public {
                lobby.public = public;
                lobby.code = (!public).then(ids::lobby_code);
            }
        }
        if new_code && !lobby.public {
            lobby.code = Some(ids::lobby_code());
            lobby.code_tries = Window::new();
        }
        lobby.bump();
        hub.ok(req);
        self.broadcast_lobby(hub, &id, None);
        Ok(())
    }

    pub(crate) fn seat_update(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let index = f.uint("seat", 63)? as usize;
        let choice = f.get("choice").cloned();
        let new_ready = f.opt_bool("ready")?;
        let new_name = match f.opt_str("name", 16)? {
            Some(n) if !valid_name(n) => {
                return Err(bad("name must be 1 to 16 characters, no control or format character"))
            }
            n => n.map(str::to_string),
        };
        if let Some(c) = &choice {
            canonical(c).map_err(|_| bad("choice is not hashable JSON (§2)"))?;
        }
        let (id, lobby) = self.own_lobby(hub, req.sid)?;
        let seat = lobby.seats.get(index).ok_or(Fail::new(Code::NotFound, "no such seat"))?;
        if seat.device() != Some(req.sid) {
            return fail(Code::NotAllowed, "only the seat's device changes it");
        }
        if new_name.is_some() && !matches!(seat, Seat::Human { player_id: None, .. }) {
            return fail(Code::NotAllowed, "only a guest seat's name can change");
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
        hub.ok(req);
        self.broadcast_lobby(hub, &id, None);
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
        let seat = lobby.seats.get(index).ok_or(Fail::new(Code::NotFound, "no such seat"))?;
        if matches!(seat, Seat::Human { .. }) {
            return fail(Code::WrongState, "the seat holds a human; kick it first");
        }
        if on_server && !self.features.server_bots.contains(&bot) {
            return fail(Code::NotFound, "this server does not run that bot");
        }
        let lobby = hub.lobbies.get_mut(&id).expect("own_lobby found it");
        lobby.seats[index] =
            Seat::Bot { sid: (!on_server).then_some(req.sid), bot, name: "BOT".into(), choice: None, ready: on_server };
        lobby.bump();
        hub.ok(req);
        self.broadcast_lobby(hub, &id, None);
        Ok(())
    }

    /// `seat.clear` (§5.3): the host empties a bot seat; human seats leave through `seat.kick`.
    pub(crate) fn seat_clear(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let index = f.uint("seat", 63)? as usize;
        let (id, lobby) = self.own_lobby(hub, req.sid)?;
        if !lobby.is_host(req.sid) {
            return fail(Code::NotAllowed, "only the host clears seats");
        }
        match lobby.seats.get(index) {
            None => return fail(Code::NotFound, "no such seat"),
            Some(Seat::Human { .. }) => return fail(Code::WrongState, "a human seat is freed with seat.kick"),
            Some(Seat::Empty) => {
                hub.ok(req);
                return Ok(());
            }
            Some(Seat::Bot { .. }) => {}
        }
        let lobby = hub.lobbies.get_mut(&id).expect("own_lobby found it");
        lobby.seats[index] = Seat::Empty;
        lobby.bump();
        hub.ok(req);
        self.broadcast_lobby(hub, &id, None);
        Ok(())
    }

    /// `seat.kick` (§5.3): frees every seat of that seat's device, which gets `lobby.left{kicked}`.
    /// A server bot seat is simply emptied.
    pub(crate) fn seat_kick(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let index = f.uint("seat", 63)? as usize;
        let (id, lobby) = self.own_lobby(hub, req.sid)?;
        if !lobby.is_host(req.sid) {
            return fail(Code::NotAllowed, "only the host kicks");
        }
        let seat = lobby.seats.get(index).ok_or(Fail::new(Code::NotFound, "no such seat"))?;
        let owner = match seat {
            Seat::Empty => return fail(Code::WrongState, "the seat is already empty"),
            s => s.device(),
        };
        if owner == Some(req.sid) {
            return fail(Code::WrongState, "the host does not kick itself; use lobby.leave or seat.clear");
        }
        let lobby = hub.lobbies.get_mut(&id).expect("own_lobby found it");
        match owner {
            None => {
                lobby.seats[index] = Seat::Empty;
                lobby.bump();
                hub.ok(req);
                self.broadcast_lobby(hub, &id, None);
            }
            Some(owner) => {
                hub.ok(req);
                self.leave_lobby(hub, owner, LeftReason::Kicked);
            }
        }
        Ok(())
    }

    /// The session's lobby as a member device (not a spectator).
    pub(crate) fn own_lobby<'h>(&self, hub: &'h Hub, sid: SessionId) -> Result<(String, &'h Lobby), Fail> {
        let id = hub.session(sid)?.lobby.clone().ok_or(Fail::new(Code::WrongState, "not in a lobby"))?;
        let lobby = hub.lobbies.get(&id).ok_or(Fail::new(Code::WrongState, "not in a lobby"))?;
        if lobby.spectators.contains(&sid) {
            return fail(Code::NotAllowed, "spectators change nothing");
        }
        Ok((id, lobby))
    }

    /// Sends every member its own `lobby.state` (`you` differs). `answer` is the request this state
    /// answers: that device's copy carries `re`; no other copy does.
    pub(crate) fn broadcast_lobby(&self, hub: &mut Hub, id: &str, answer: Option<Req>) {
        let Some(lobby) = hub.lobbies.get(id) else { return };
        let states: Vec<(SessionId, Value)> =
            lobby.audience().into_iter().map(|sid| (sid, lobby.state_json(sid))).collect();
        for (sid, state) in states {
            match answer {
                Some(r) if r.sid == sid => hub.reply(r, state),
                _ => hub.send(sid, state),
            }
        }
    }

    /// Creates a lobby hosted by the server for a queue match (§6).
    pub(crate) fn queue_lobby(
        &self,
        hub: &mut Hub,
        queue: &crate::features::QueueSpec,
        game: GameTriple,
        entries: &[(SessionId, Vec<LocalPlayer>)],
        rules: Value,
        rules_hash: String,
    ) -> String {
        let seats: usize = entries.iter().map(|(_, p)| p.len()).sum();
        let mut lobby = Lobby {
            id: ids::uid(),
            revision: 1,
            host: Host::Server,
            public: false,
            code: None,
            rules,
            rules_hash,
            input: queue.input.clone(),
            seats: vec![Seat::Empty; seats],
            devices: Vec::new(),
            next_handle: 0,
            spectators: Vec::new(),
            game,
            queue: Some(queue.name.clone()),
            phase: Phase::Open,
            code_tries: Window::new(),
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

/// Frees every seat of a device and removes it from the members; the host passes on if needed.
fn free_device(lobby: &mut Lobby, sid: SessionId) {
    for seat in lobby.seats.iter_mut() {
        if seat.device() == Some(sid) {
            *seat = Seat::Empty;
        }
    }
    lobby.devices.retain(|(s, _)| *s != sid);
    if lobby.is_host(sid) {
        if let Some(next) = lobby.next_host() {
            lobby.host = Host::Device(next);
        }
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
