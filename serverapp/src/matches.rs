//! Match start (§7): seed, frozen lobby, agreement check, `match.go`/`match.abort`, and signaling (§8.1).

use crate::canonical::canonical;
use crate::hub::{Hub, Req, SessionId, Shared};
use crate::ids;
use crate::lobby::{Host, Phase, Seat};
use crate::proto::{bad, fail, Code, Fail, Fields};
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::time::Instant;

/// `match.peer_silent.inputs` holds at most this many ticks (§9: the last 128).
const SILENT_TICKS: usize = 128;

/// Why a match stops before its end (`match.abort.reason`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum AbortReason {
    Agreement,
    Reject,
    Timeout,
    Link,
    Left,
}

impl AbortReason {
    pub fn as_str(self) -> &'static str {
        match self {
            AbortReason::Agreement => "agreement",
            AbortReason::Reject => "reject",
            AbortReason::Timeout => "timeout",
            AbortReason::Link => "link",
            AbortReason::Left => "left",
        }
    }
}

/// One peer of a match: a device, or the server running its bots (§5.4).
#[derive(Clone, Debug)]
pub struct Peer {
    pub peer: u8,
    /// None for the server peer.
    pub device: Option<SessionId>,
    pub seats: Vec<usize>,
    pub agreement: Option<String>,
    pub report_token: Option<String>,
    /// canonical({tick, outcome, places, state_hash}) and the JSON it came from (§10).
    pub result: Option<(Vec<u8>, Value)>,
    /// Dropped by `match.drop` (§9.2): its seats read `neutral`, it cannot rejoin, its result is not taken.
    pub dropped: bool,
    /// Its session was released or it left during play; it is dropped at the first silence report.
    pub gone: bool,
    /// It reported `match.desync`.
    pub desync: bool,
}

/// One `match.peer_silent` (§9.2): what the reporter holds of the silent peer.
#[derive(Clone, Debug)]
pub struct SilentReport {
    pub held: u32,
    /// The silent peer's inputs for ticks `held + 1 - n … held`, in INPUT body form.
    pub inputs: Vec<u8>,
    pub first_tick: u32,
    pub at: Instant,
}

#[derive(Clone, Debug)]
pub struct Match {
    pub id: String,
    pub lobby: String,
    /// The `match.prepare` message, resent on resume and to late spectators.
    pub prepare: Value,
    pub peers: Vec<Peer>,
    pub prepared_at: Instant,
    pub playing: bool,
    pub played_at: Option<Instant>,
    pub queue: Option<String>,
    /// When the first `match.result` arrived; the others have `timers.results` to follow.
    pub first_result_at: Option<Instant>,
    /// Seats as frozen at `match.prepare`, for results and ratings.
    pub seats: Vec<Seat>,
    /// Silent peer → reporter peer → its report (§9.2).
    pub silent: BTreeMap<u8, BTreeMap<u8, SilentReport>>,
    /// Some peer was dropped: the match is never rated (§10).
    pub had_drop: bool,
    /// TURN usernames issued for this match, with the peer each belongs to (§8.3).
    pub turn_users: Vec<(String, u8)>,
}

impl Match {
    pub fn peer_of(&self, sid: SessionId) -> Option<&Peer> {
        self.peers.iter().find(|p| p.device == Some(sid))
    }

    pub fn human_peers(&self) -> impl Iterator<Item = &Peer> {
        self.peers.iter().filter(|p| p.device.is_some())
    }

    /// Device peers still in play: not dropped.
    pub fn live_peers(&self) -> impl Iterator<Item = &Peer> {
        self.human_peers().filter(|p| !p.dropped)
    }

    pub fn input_bytes(&self) -> usize {
        self.prepare["input"]["input_bytes"].as_u64().unwrap_or(1) as usize
    }

    pub fn desync(&self) -> bool {
        self.peers.iter().any(|p| p.desync)
    }
}

/// The object every peer hashes (§7 step 3): `tfnet` and the members copied from `match.prepare`.
pub fn agreement_object(tfnet: u32, prepare: &Value) -> Value {
    json!({
        "game": prepare["game"], "input": prepare["input"], "match": prepare["match"], "peers": prepare["peers"],
        "rules_hash": prepare["rules_hash"], "seats": prepare["seats"], "seed": prepare["seed"], "tfnet": tfnet,
    })
}

/// `agreement` = SHA-256("tfnet1/match\n" ‖ canonical(object)), base64url.
pub fn agreement(object: &Value) -> Option<String> {
    let bytes = canonical(object).ok()?;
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
        let match_id = ids::uid();
        let seed = ids::seed();
        let members = hub.lobbies.get(lobby_id).expect("caller checked the lobby").devices.clone();
        // `link.direct` only when the server offers it and every device asked for it (§4.1, §7).
        let direct = self.features.direct
            && members.iter().all(|(sid, _)| hub.sessions.get(sid).is_some_and(|s| s.wants_direct));
        let lobby = hub.lobbies.get_mut(lobby_id).expect("caller checked the lobby");
        let mut peers: Vec<Peer> = Vec::new();
        for (sid, _) in &lobby.devices {
            let seats = lobby.seats_of(*sid);
            if !seats.is_empty() {
                peers.push(Peer::new(peers.len() as u8, Some(*sid), seats));
            }
        }
        let bot_seats: Vec<usize> = (0..lobby.seats.len()).filter(|i| lobby.seats[*i].is_server_bot()).collect();
        if !bot_seats.is_empty() {
            peers.push(Peer::new(peers.len() as u8, None, bot_seats));
        }
        let seats = Value::Array(lobby.seats_json());
        let peers_json: Vec<Value> = peers
            .iter()
            .map(|p| {
                let device = p.device.and_then(|d| lobby.handle(d)).unwrap_or_else(|| "server".into());
                json!({ "peer": p.peer, "device": device, "seats": p.seats })
            })
            .collect();
        let game = json!({ "id": lobby.game.id, "version": lobby.game.version, "build": lobby.game.build });
        let prepare = json!({
            "type": "match.prepare", "match": match_id, "seed": seed, "game": game, "rules": lobby.rules,
            "rules_hash": lobby.rules_hash, "seats": seats, "peers": peers_json, "input": lobby.input,
            "link": { "relay": self.features.relay, "direct": direct }, "self": null,
        });
        // The server peer agrees over the same object as every device (§5.4).
        if let Some(server_peer) = peers.iter_mut().find(|p| p.device.is_none()) {
            server_peer.agreement = agreement(&agreement_object(1, &prepare));
        }
        lobby.phase = Phase::Preparing(match_id.clone());
        let audience = lobby.audience();
        let m = Match {
            id: match_id.clone(),
            lobby: lobby_id.to_string(),
            prepare: prepare.clone(),
            peers,
            prepared_at: Instant::now(),
            playing: false,
            played_at: None,
            queue: lobby.queue.clone(),
            first_result_at: None,
            seats: lobby.seats.clone(),
            silent: BTreeMap::new(),
            had_drop: false,
            turn_users: Vec::new(),
        };
        hub.matches.insert(match_id.clone(), m);
        tracing::debug!(peers = hub.matches[&match_id].peers.len(), "match prepared");
        // The answer first, then the broadcast it caused.
        if let Some(r) = req {
            hub.ok(r);
        }
        for sid in audience {
            if !present(hub, sid, lobby_id) {
                continue;
            }
            let own = prepare_for(&hub.matches[&match_id], sid);
            hub.send(sid, own);
        }
    }

    pub(crate) fn match_ready(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?.to_string();
        let value = f.str("agreement", 64)?.to_string();
        if ids::b64_decode(&value).is_none_or(|b| b.len() != 32) {
            return Err(bad("agreement is 32 bytes in base64url"));
        }
        let m = hub.matches.get_mut(&match_id).ok_or(Fail::new(Code::NotFound, "no such match"))?;
        let Some(peer) = m.peers.iter_mut().find(|p| p.device == Some(req.sid)) else {
            return fail(Code::NotAllowed, "not a peer of this match");
        };
        if m.playing {
            return fail(Code::WrongState, "the match already started");
        }
        // A repeated `match.ready` is ignored if equal and refused if different (§7.1).
        match &peer.agreement {
            Some(a) if *a == value => return Ok(()),
            Some(_) => return fail(Code::WrongState, "this peer already sent another agreement"),
            None => {}
        }
        peer.agreement = Some(value.clone());
        let mismatch = m.peers.iter().filter_map(|p| p.agreement.as_ref()).any(|a| *a != value);
        if mismatch {
            tracing::debug!("agreement mismatch; aborting match");
            self.abort_match(hub, &match_id, AbortReason::Agreement);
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

    /// Stops a match: every member and spectator gets `match.abort` and the lobby reopens.
    pub(crate) fn abort_match(&self, hub: &mut Hub, match_id: &str, reason: AbortReason) {
        let Some(m) = hub.matches.remove(match_id) else { return };
        tracing::debug!(reason = reason.as_str(), "match aborted");
        self.match_removed(hub, &m);
        let abort = json!({ "type": "match.abort", "match": match_id, "reason": reason.as_str() });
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
    /// A queue lobby closes when its match ends (§6); a lobby without a human seat closes too.
    pub(crate) fn reopen_lobby(&self, hub: &mut Hub, lobby_id: &str) {
        let Some(lobby) = hub.lobbies.get(lobby_id) else { return };
        let gone: Vec<SessionId> =
            lobby.devices.iter().map(|(s, _)| *s).filter(|s| !present(hub, *s, lobby_id)).collect();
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
        lobby.unready();
        let next_host = lobby.next_host();
        if queue_lobby || next_host.is_none() {
            self.close_lobby(hub, lobby_id);
            return;
        }
        if let Host::Device(h) = lobby.host {
            if gone.contains(&h) || !lobby.has_human_seat(h) {
                lobby.host = Host::Device(next_host.expect("checked"));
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
        let Some(m) = hub.matches.get_mut(&match_id) else { return };
        if !m.playing {
            self.abort_match(hub, &match_id, AbortReason::Left);
            return;
        }
        let Some(peer) = m.peers.iter_mut().find(|p| p.device == Some(sid)) else { return };
        if peer.dropped {
            return;
        }
        // §9.2: a released session is dropped; the drop needs a report of what the others hold.
        peer.gone = true;
        let silent = peer.peer;
        if m.silent.get(&silent).is_some_and(|r| !r.is_empty()) {
            self.drop_peer(hub, &match_id, silent);
        } else {
            self.match_if_no_one_left(hub, &match_id);
        }
    }

    /// `match.reject` (§7, §9.2): a peer refuses the prepare, or lacks history after a drop. Abort at once.
    pub(crate) fn match_reject(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?.to_string();
        match f.str("reason", 16)? {
            "rules_hash" | "game" | "invalid" | "history" => {}
            _ => return Err(bad("reason is rules_hash, game, invalid or history")),
        }
        let m = hub.matches.get(&match_id).ok_or(Fail::new(Code::NotFound, "no such match"))?;
        if m.peer_of(req.sid).is_none_or(|p| p.dropped) {
            return fail(Code::NotAllowed, "not a peer of this match");
        }
        hub.ok(req);
        self.abort_match(hub, &match_id, AbortReason::Reject);
        Ok(())
    }

    /// `match.peer_silent` (§9.2): a device peer heard nothing from `peer` for 15 s.
    pub(crate) fn match_peer_silent(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?.to_string();
        let silent = f.uint("peer", 63)? as u8;
        let held = f.uint("held", u32::MAX as u64)? as u32;
        let inputs = f.str("inputs", 4 * 64 * 64 * SILENT_TICKS)?;
        let inputs = ids::b64_decode_canonical(inputs).ok_or_else(|| bad("inputs is base64url"))?;
        let m = hub.matches.get_mut(&match_id).ok_or(Fail::new(Code::NotFound, "no such match"))?;
        let reporter = match m.peer_of(req.sid) {
            Some(p) if !p.dropped => p.peer,
            _ => return fail(Code::NotAllowed, "not a peer of this match"),
        };
        let Some(target) = m.peers.iter().find(|p| p.peer == silent && p.device.is_some() && p.peer != reporter) else {
            return fail(Code::NotAllowed, "peer is another device peer of this match");
        };
        if target.dropped {
            return Ok(());
        }
        // Ticks held − 127 … held, those ≥ 0, each `seats × input_bytes` bytes.
        let per_tick = target.seats.len() * m.input_bytes();
        let ticks = held as usize + 1;
        let count = ticks.min(SILENT_TICKS);
        if inputs.len() != count * per_tick {
            return Err(bad("inputs holds the silent peer's last 128 ticks up to held"));
        }
        let report = SilentReport { held, inputs, first_tick: (ticks - count) as u32, at: Instant::now() };
        let reports = m.silent.entry(silent).or_default();
        reports.insert(reporter, report);
        let reported: Vec<u8> = reports.keys().copied().collect();
        let gone = target.gone;
        let everyone = m.live_peers().filter(|p| p.peer != silent).all(|p| reported.contains(&p.peer));
        hub.ok(req);
        if everyone || gone {
            self.drop_peer(hub, &match_id, silent);
        }
        Ok(())
    }

    /// Drops `silent` (§9.2): `match.drop` with the inputs of the report that held most.
    fn drop_peer(&self, hub: &mut Hub, match_id: &str, silent: u8) {
        let Some(m) = hub.matches.get_mut(match_id) else { return };
        let Some(best) = m.silent.get(&silent).and_then(|r| r.values().max_by_key(|r| r.held)).cloned() else { return };
        let Some(peer) = m.peers.iter_mut().find(|p| p.peer == silent) else { return };
        peer.dropped = true;
        m.had_drop = true;
        m.silent.remove(&silent);
        let drop = json!({
            "type": "match.drop", "match": match_id, "peer": silent, "from_tick": best.held as u64 + 1,
            "first_tick": best.first_tick, "inputs": ids::b64(&best.inputs),
        });
        tracing::debug!(peer = silent, "peer dropped");
        let lobby_id = m.lobby.clone();
        self.stop_peer_relay(match_id, silent);
        if let Some(lobby) = hub.lobbies.get(&lobby_id) {
            for sid in lobby.audience() {
                if present(hub, sid, &lobby_id) {
                    hub.send(sid, drop.clone());
                }
            }
        }
        self.match_if_no_one_left(hub, match_id);
        self.try_finish(hub, match_id, false);
    }

    /// No device peer left in play: the match ends without a result.
    fn match_if_no_one_left(&self, hub: &mut Hub, match_id: &str) {
        let Some(m) = hub.matches.get(match_id) else { return };
        if m.live_peers().all(|p| p.gone) {
            self.try_finish(hub, match_id, true);
        }
    }

    pub(crate) fn signal(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?;
        let to = f.uint("to", 255)?;
        let data = f.get("data").cloned().ok_or_else(|| bad("data is required"))?;
        let m = hub.matches.get(match_id).ok_or(Fail::new(Code::NotAllowed, "not a peer of this match"))?;
        let from =
            m.peer_of(req.sid).filter(|p| !p.dropped).ok_or(Fail::new(Code::NotAllowed, "not a peer of this match"))?;
        let target = m
            .peers
            .iter()
            .find(|p| p.peer as u64 == to && p.peer != from.peer && !p.dropped)
            .and_then(|p| p.device)
            .ok_or(Fail::new(Code::NotAllowed, "signal goes to another device peer of the same match"))?;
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
        let prepare = prepare_for(m, sid);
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

    /// Aborts matches whose peers did not all send `match.ready` in time, and matches whose silence
    /// reports stayed split for `timers.silent_split` (§9.2).
    pub(crate) fn tick_matches(&self, hub: &mut Hub, now: Instant) {
        let late: Vec<String> = hub
            .matches
            .values()
            .filter(|m| !m.playing && now.saturating_duration_since(m.prepared_at) >= self.cfg.timers.ready)
            .map(|m| m.id.clone())
            .collect();
        for id in late {
            self.abort_match(hub, &id, AbortReason::Timeout);
        }
        let split: Vec<String> = hub
            .matches
            .values()
            .filter(|m| {
                m.silent.values().any(|reports| {
                    reports
                        .values()
                        .map(|r| r.at)
                        .min()
                        .is_some_and(|first| now.saturating_duration_since(first) >= self.cfg.timers.silent_split)
                })
            })
            .map(|m| m.id.clone())
            .collect();
        for id in split {
            self.abort_match(hub, &id, AbortReason::Link);
        }
    }
}

impl Peer {
    fn new(peer: u8, device: Option<SessionId>, seats: Vec<usize>) -> Peer {
        Peer {
            peer,
            device,
            seats,
            agreement: None,
            report_token: None,
            result: None,
            dropped: false,
            gone: false,
            desync: false,
        }
    }
}

/// The recipient's own copy of `match.prepare`: `self` is its peer, null for a spectator (§7).
pub(crate) fn prepare_for(m: &Match, sid: SessionId) -> Value {
    let mut own = m.prepare.clone();
    own["self"] = json!(m.peer_of(sid).map(|p| p.peer));
    own
}

/// True when the session is still a member (or spectator) of the lobby.
pub(crate) fn present(hub: &Hub, sid: SessionId, lobby_id: &str) -> bool {
    hub.sessions.get(&sid).is_some_and(|s| s.lobby.as_deref() == Some(lobby_id))
}
