//! Match start (§7): seed, frozen lobby, agreement check, `match.go`/`match.abort`, and signaling (§8.1).

use crate::canonical::canonical;
use crate::hub::{Hub, Req, SessionId, Shared};
use crate::ids;
use crate::lobby::{Host, Phase, Seat};
use crate::proto::{bad, fail, Code, Fail, Fields};
use serde_json::{json, Value};
use std::time::Instant;

/// One peer of a match: a device, or the server running its bots (§5.4).
#[derive(Clone, Debug)]
pub struct Peer {
    pub peer: u8,
    /// None for the server peer.
    pub device: Option<SessionId>,
    pub seats: Vec<usize>,
    pub agreement: Option<String>,
    pub report_token: Option<String>,
    pub result: Option<Value>,
    pub lost: bool,
}

#[derive(Clone, Debug)]
pub struct Match {
    pub id: String,
    pub lobby: String,
    pub seed: String,
    /// The `match.prepare` message, resent on resume and to late spectators.
    pub prepare: Value,
    pub peers: Vec<Peer>,
    pub prepared_at: Instant,
    pub playing: bool,
    pub played_at: Option<Instant>,
    pub queue: Option<String>,
    pub desync: bool,
    /// When the first `match.result` arrived; the others have `timers.results` to follow.
    pub first_result_at: Option<Instant>,
    /// Seats as frozen at `match.prepare`, for results and ratings.
    pub seats: Vec<Seat>,
}

impl Match {
    pub fn peer_of(&self, sid: SessionId) -> Option<&Peer> {
        self.peers.iter().find(|p| p.device == Some(sid))
    }

    pub fn human_peers(&self) -> impl Iterator<Item = &Peer> {
        self.peers.iter().filter(|p| p.device.is_some())
    }
}

/// `agreement` = SHA-256("tfnet1/match\n" ‖ canonical({build, input, match, rules_hash, seats, seed})), base64url.
pub fn agreement(build: &str, input: &Value, match_id: &str, rules_hash: &str, seats: &Value, seed: &str) -> Option<String> {
    let doc = json!({ "build": build, "input": input, "match": match_id, "rules_hash": rules_hash, "seats": seats, "seed": seed });
    let bytes = canonical(&doc).ok()?;
    Some(ids::b64(&ids::sha256(&[b"tfnet1/match\n", &bytes])))
}

impl Shared {
    pub(crate) fn match_start(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let revision = f.uint("revision", u32::MAX as u64)? as u32;
        let (id, lobby) = self.own_lobby(hub, req.sid)?;
        if !lobby.is_host(req.sid) {
            return fail(Code::NotAllowed, "only the host starts the match");
        }
        if lobby.phase != Phase::Open {
            return fail(Code::WrongState, "a match is already starting or running");
        }
        if revision != lobby.revision {
            return fail(Code::StaleRevision, "the lobby changed since that revision");
        }
        let all_ready = lobby.seats.iter().all(|s| match s {
            Seat::Human { ready, .. } | Seat::Bot { sid: Some(_), ready, .. } => *ready,
            _ => true,
        });
        if !all_ready || !lobby.seats.iter().any(|s| matches!(s, Seat::Human { .. })) {
            return fail(Code::WrongState, "every human seat must be ready");
        }
        self.prepare_match(hub, &id, Some(req));
        Ok(())
    }

    /// Freezes the lobby and sends `match.prepare` to every member and spectator (§7 step 2).
    pub(crate) fn prepare_match(&self, hub: &mut Hub, lobby_id: &str, req: Option<Req>) {
        let lobby = hub.lobbies.get_mut(lobby_id).expect("caller checked the lobby");
        let match_id = ids::uid();
        let seed = ids::seed();
        let mut peers: Vec<Peer> = Vec::new();
        for (sid, _) in &lobby.devices {
            let seats = lobby.seats_of(*sid);
            if !seats.is_empty() {
                peers.push(Peer { peer: peers.len() as u8, device: Some(*sid), seats, agreement: None, report_token: None, result: None, lost: false });
            }
        }
        let bot_seats: Vec<usize> = (0..lobby.seats.len()).filter(|i| lobby.seats[*i].is_server_bot()).collect();
        if !bot_seats.is_empty() {
            peers.push(Peer { peer: peers.len() as u8, device: None, seats: bot_seats, agreement: None, report_token: None, result: None, lost: false });
        }
        let seats = Value::Array(lobby.seats_json());
        let peers_json: Vec<Value> = peers
            .iter()
            .map(|p| {
                let device = p.device.and_then(|d| lobby.handle(d)).unwrap_or_else(|| "server".into());
                json!({ "peer": p.peer, "device": device, "seats": p.seats })
            })
            .collect();
        let prepare = json!({
            "type": "match.prepare", "match": match_id, "seed": seed, "rules": lobby.rules,
            "rules_hash": lobby.rules_hash, "seats": seats, "peers": peers_json, "input": self.cfg.input,
            "link": { "relay": self.features.relay, "direct": true },
        });
        // The server peer agrees with the lobby's build: every member shares it (§4.1).
        if let Some(server_peer) = peers.iter_mut().find(|p| p.device.is_none()) {
            server_peer.agreement = agreement(&lobby.game.build, &self.cfg.input, &match_id, &lobby.rules_hash, &seats, &seed);
        }
        lobby.phase = Phase::Preparing(match_id.clone());
        let audience = lobby.audience();
        let m = Match {
            id: match_id.clone(),
            lobby: lobby_id.to_string(),
            seed,
            prepare: prepare.clone(),
            peers,
            prepared_at: Instant::now(),
            playing: false,
            played_at: None,
            queue: lobby.queue.clone(),
            desync: false,
            first_result_at: None,
            seats: lobby.seats.clone(),
        };
        hub.matches.insert(match_id.clone(), m);
        tracing::debug!(peers = hub.matches[&match_id].peers.len(), "match prepared");
        for sid in audience {
            if !present(hub, sid, lobby_id) {
                continue;
            }
            match req {
                Some(r) if r.sid == sid => hub.reply(r, prepare.clone()),
                _ => hub.send(sid, prepare.clone()),
            }
        }
    }

    pub(crate) fn match_ready(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?.to_string();
        let value = f.str("agreement", 64)?.to_string();
        if ids::b64_decode(&value).is_none_or(|b| b.len() != 32) {
            return Err(bad("agreement is 32 bytes in base64url"));
        }
        let m = hub.matches.get_mut(&match_id).ok_or(Fail { code: Code::NotFound, message: "no such match" })?;
        let Some(peer) = m.peers.iter_mut().find(|p| p.device == Some(req.sid)) else {
            return fail(Code::NotAllowed, "not a peer of this match");
        };
        if m.playing {
            return fail(Code::WrongState, "the match already started");
        }
        if peer.agreement.as_ref().is_some_and(|a| *a != value) {
            self.abort_match(hub, &match_id, "agreement");
            return Ok(());
        }
        peer.agreement = Some(value.clone());
        let mismatch = m.peers.iter().filter_map(|p| p.agreement.as_ref()).any(|a| *a != value);
        if mismatch {
            tracing::debug!("agreement mismatch; aborting match");
            self.abort_match(hub, &match_id, "agreement");
            return Ok(());
        }
        if m.peers.iter().all(|p| p.agreement.is_some()) {
            self.go(hub, &match_id);
        }
        Ok(())
    }

    /// Every peer agreed: start the match (§7 step 4).
    fn go(&self, hub: &mut Hub, match_id: &str) {
        let reports = self.features.reports;
        let m = hub.matches.get_mut(match_id).expect("caller checked");
        m.playing = true;
        m.played_at = Some(Instant::now());
        let mut sends = Vec::new();
        for p in m.peers.iter_mut() {
            let Some(sid) = p.device else { continue };
            let mut go = json!({ "type": "match.go", "match": match_id });
            if reports {
                let token = ids::b64(&ids::random_bytes::<24>());
                go["report_token"] = json!(token);
                p.report_token = Some(token);
            }
            sends.push((sid, go));
        }
        let lobby_id = m.lobby.clone();
        let tokens: Vec<String> = m.peers.iter().filter_map(|p| p.report_token.clone()).collect();
        let expires = Instant::now() + crate::ending::REPORT_TOKEN_LIFETIME;
        for t in tokens {
            hub.report_tokens.insert(t, (match_id.to_string(), expires));
        }
        if let Some(lobby) = hub.lobbies.get_mut(&lobby_id) {
            lobby.phase = Phase::Playing(match_id.to_string());
        }
        for (sid, go) in sends {
            hub.send(sid, go);
        }
        self.match_started(hub, match_id);
        tracing::debug!("match go");
    }

    /// Stops a match before play: every member and spectator gets `match.abort` and the lobby reopens.
    pub(crate) fn abort_match(&self, hub: &mut Hub, match_id: &str, reason: &str) {
        let Some(m) = hub.matches.remove(match_id) else { return };
        self.match_removed(hub, &m);
        let abort = json!({ "type": "match.abort", "match": match_id, "reason": reason });
        if let Some(lobby) = hub.lobbies.get(&m.lobby) {
            for sid in lobby.audience() {
                if present(hub, sid, &m.lobby) {
                    hub.send(sid, abort.clone());
                }
            }
        }
        self.reopen_lobby(hub, &m.lobby);
    }

    /// After a match: free the seats of devices that left, set `ready` false, and send the state.
    /// A queue lobby has no host to start again and closes instead.
    pub(crate) fn reopen_lobby(&self, hub: &mut Hub, lobby_id: &str) {
        let Some(lobby) = hub.lobbies.get(lobby_id) else { return };
        let gone: Vec<SessionId> = lobby.devices.iter().map(|(s, _)| *s).filter(|s| !present(hub, *s, lobby_id)).collect();
        let queue_lobby = lobby.queue.is_some();
        let lobby = hub.lobbies.get_mut(lobby_id).expect("checked");
        lobby.phase = Phase::Open;
        for sid in &gone {
            for seat in lobby.seats.iter_mut() {
                if seat.device() == Some(*sid) {
                    *seat = Seat::Empty;
                }
            }
        }
        lobby.devices.retain(|(s, _)| !gone.contains(s));
        for seat in lobby.seats.iter_mut() {
            match seat {
                Seat::Human { ready, .. } | Seat::Bot { sid: Some(_), ready, .. } => *ready = false,
                _ => {}
            }
        }
        let has_human = lobby.devices.iter().any(|(d, _)| lobby.has_human_seat(*d));
        if queue_lobby || !has_human {
            self.close_lobby(hub, lobby_id);
            return;
        }
        if let Host::Device(h) = lobby.host {
            if gone.contains(&h) {
                let next = lobby.devices.iter().map(|(s, _)| *s).find(|s| lobby.has_human_seat(*s));
                lobby.host = Host::Device(next.expect("has_human checked"));
            }
        }
        lobby.bump();
        self.broadcast_lobby(hub, lobby_id, None);
    }

    /// A device left a lobby whose match is starting or running.
    pub(crate) fn device_left_match(&self, hub: &mut Hub, lobby_id: &str, sid: SessionId) {
        let Some(lobby) = hub.lobbies.get(lobby_id) else { return };
        let match_id = match &lobby.phase {
            Phase::Open => return,
            Phase::Preparing(m) | Phase::Playing(m) => m.clone(),
        };
        let was_host = lobby.is_host(sid);
        let Some(m) = hub.matches.get_mut(&match_id) else { return };
        if !m.playing {
            self.abort_match(hub, &match_id, if was_host { "host" } else { "left" });
            return;
        }
        let Some(peer) = m.peers.iter_mut().find(|p| p.device == Some(sid)) else { return };
        peer.lost = true;
        let lost = json!({ "type": "match.peer_lost", "match": match_id, "peer": peer.peer });
        let others: Vec<SessionId> = m.peers.iter().filter(|p| !p.lost).filter_map(|p| p.device).collect();
        let watchers = hub.lobbies.get(lobby_id).map(|l| l.spectators.clone()).unwrap_or_default();
        for o in others.into_iter().chain(watchers) {
            hub.send(o, lost.clone());
        }
        self.peer_gone(hub, &match_id);
    }

    pub(crate) fn signal(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?;
        let to = f.uint("to", 255)?;
        let data = f.get("data").cloned().ok_or_else(|| bad("data is required"))?;
        let m = hub.matches.get(match_id).ok_or(Fail { code: Code::NotAllowed, message: "not a peer of this match" })?;
        let from = m.peer_of(req.sid).ok_or(Fail { code: Code::NotAllowed, message: "not a peer of this match" })?;
        let target = m
            .peers
            .iter()
            .find(|p| p.peer as u64 == to && p.peer != from.peer && !p.lost)
            .and_then(|p| p.device)
            .ok_or(Fail { code: Code::NotAllowed, message: "signal goes to another device peer of the same match" })?;
        let msg = json!({ "type": "signal", "match": match_id, "from": from.peer, "data": data });
        hub.send(target, msg);
        Ok(())
    }

    /// A spectator or resumed device gets the running match's `match.prepare` (and its own `match.go`).
    pub(crate) fn resend_match(&self, hub: &mut Hub, sid: SessionId, lobby_id: &str) {
        let Some(lobby) = hub.lobbies.get(lobby_id) else { return };
        let match_id = match &lobby.phase {
            Phase::Open => return,
            Phase::Preparing(m) | Phase::Playing(m) => m.clone(),
        };
        let Some(m) = hub.matches.get(&match_id) else { return };
        let prepare = m.prepare.clone();
        let go = m.peer_of(sid).filter(|_| m.playing).map(|p| {
            let mut go = json!({ "type": "match.go", "match": match_id });
            if let Some(t) = &p.report_token {
                go["report_token"] = json!(t);
            }
            go
        });
        hub.send(sid, prepare);
        if let Some(go) = go {
            hub.send(sid, go);
        }
    }

    /// Aborts matches whose peers did not all send `match.ready` in time.
    pub(crate) fn tick_matches(&self, hub: &mut Hub, now: Instant) {
        let late: Vec<String> = hub
            .matches
            .values()
            .filter(|m| !m.playing && now.duration_since(m.prepared_at) >= self.cfg.timers.ready)
            .map(|m| m.id.clone())
            .collect();
        for id in late {
            self.abort_match(hub, &id, "timeout");
        }
    }
}

/// True when the session is still a member (or spectator) of the lobby.
pub(crate) fn present(hub: &Hub, sid: SessionId, lobby_id: &str) -> bool {
    hub.sessions.get(&sid).is_some_and(|s| s.lobby.as_deref() == Some(lobby_id))
}
