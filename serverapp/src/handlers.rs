//! Routes every message after `hello`/`identify` to its feature, and the session lifecycle hooks.

use crate::hub::{Hub, Req, SessionId, Shared};
use crate::lobbies::LeftReason;
use crate::lobby::Phase;
use crate::proto::{fail, Code, Fail, Fields};
use std::time::{Duration, Instant};

/// How long an ended match is remembered, so that late messages about it are ignored (§7.1).
const ENDED_MATCH_MEMORY: Duration = Duration::from_secs(600);

/// The feature each message type belongs to, for `feature_off` (§3).
fn feature_of(kind: &str) -> Option<&'static str> {
    Some(match kind {
        "lobby.create" | "lobby.list" | "lobby.join" | "lobby.leave" | "lobby.update" | "seat.update" | "seat.kick"
        | "seat.bot" | "seat.clear" | "match.start" => "lobbies",
        "lobby.spectate" => "spectators",
        "queue.join" | "queue.leave" => "queues",
        "relay.open" => "relay",
        "turn.request" => "turn",
        "leaderboard.get" | "profile.get" => "leaderboard",
        _ => return None,
    })
}

/// A session's state in the table of §7.1.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SessionState {
    Idle,
    Queued,
    Lobby,
    Preparing,
    Playing,
}

impl SessionState {
    /// The client messages §7.1 accepts in this state; any other gets `wrong_state`.
    pub fn accepts(self, kind: &str) -> bool {
        match self {
            SessionState::Idle => matches!(
                kind,
                "identify"
                    | "lobby.create"
                    | "lobby.list"
                    | "lobby.join"
                    | "lobby.spectate"
                    | "queue.join"
                    | "leaderboard.get"
                    | "profile.get"
            ),
            SessionState::Queued => kind == "queue.leave",
            SessionState::Lobby => {
                matches!(kind, "lobby.update" | "lobby.leave" | "match.start") || kind.starts_with("seat.")
            }
            SessionState::Preparing => matches!(kind, "match.ready" | "match.reject" | "lobby.leave"),
            SessionState::Playing => matches!(
                kind,
                "signal"
                    | "relay.open"
                    | "turn.request"
                    | "match.desync"
                    | "match.peer_silent"
                    | "match.result"
                    | "lobby.leave"
            ),
        }
    }
}

impl Hub {
    pub fn state_of(&self, sid: SessionId) -> SessionState {
        let Some(s) = self.sessions.get(&sid) else { return SessionState::Idle };
        if s.queued {
            return SessionState::Queued;
        }
        match s.lobby.as_ref().and_then(|id| self.lobbies.get(id)).map(|l| &l.phase) {
            None => SessionState::Idle,
            Some(Phase::Open) => SessionState::Lobby,
            Some(Phase::Preparing(_)) => SessionState::Preparing,
            Some(Phase::Playing(_)) => SessionState::Playing,
        }
    }
}

impl Shared {
    pub(crate) fn dispatch_feature(&self, hub: &mut Hub, req: Req, kind: &str, f: &Fields) -> Result<(), Fail> {
        if let Some(feature) = feature_of(kind) {
            if !self.features.is_on(feature) {
                return fail(Code::FeatureOff, "this feature is off on this server");
            }
        }
        // Anything about an ended match is ignored (§7.1); a request id still gets its `ok`.
        if kind.starts_with("match.") || kind == "signal" || kind == "relay.open" || kind == "turn.request" {
            if let Some(m) = f.get("match").and_then(|v| v.as_str()) {
                if hub.ended_matches.contains_key(m) {
                    return Ok(());
                }
            }
        }
        if !hub.state_of(req.sid).accepts(kind) {
            return fail(Code::WrongState, "not accepted in this session state (§7.1)");
        }
        match kind {
            "identify" => self.identify(hub, req, f),
            "lobby.create" => self.lobby_create(hub, req, f),
            "lobby.list" => self.lobby_list(hub, req, f),
            "lobby.join" => self.lobby_join(hub, req, f),
            "lobby.spectate" => self.lobby_spectate(hub, req, f),
            "lobby.leave" => self.lobby_leave(hub, req),
            "lobby.update" => self.lobby_update(hub, req, f),
            "seat.update" => self.seat_update(hub, req, f),
            "seat.bot" => self.seat_bot(hub, req, f),
            "seat.kick" => self.seat_kick(hub, req, f),
            "seat.clear" => self.seat_clear(hub, req, f),
            "match.start" => self.match_start(hub, req, f),
            "match.ready" => self.match_ready(hub, req, f),
            "match.reject" => self.match_reject(hub, req, f),
            "match.peer_silent" => self.match_peer_silent(hub, req, f),
            "signal" => self.signal(hub, req, f),
            "queue.join" => self.queue_join(hub, req, f),
            "queue.leave" => self.queue_leave(hub, req),
            "match.result" => self.match_result(hub, req, f),
            "match.desync" => self.match_desync(hub, req, f),
            "relay.open" => self.relay_open(hub, req, f),
            "turn.request" => self.turn_request(hub, req, f),
            "leaderboard.get" => self.leaderboard_get(hub, req, f),
            "profile.get" => self.profile_get(hub, req, f),
            _ => fail(Code::UnknownType, "unknown message type"),
        }
    }

    /// A resumed session gets its lobby back: the current state, and a running match's start messages.
    pub(crate) fn after_resume(&self, hub: &mut Hub, sid: SessionId) {
        let Some(id) = hub.sessions.get(&sid).and_then(|s| s.lobby.clone()) else { return };
        if let Some(state) = hub.lobbies.get(&id).map(|l| l.state_json(sid)) {
            hub.send(sid, state);
        }
        self.resend_match(hub, sid, &id);
    }

    /// The connection dropped: seats stay until `resume_s` passes, but a queued device leaves its
    /// queue so it cannot stall a match it would not answer.
    pub(crate) fn after_detach(&self, hub: &mut Hub, sid: SessionId) {
        self.drop_from_queue(hub, sid);
    }

    /// The session ends for good: free its seats.
    pub(crate) fn before_release(&self, hub: &mut Hub, sid: SessionId) {
        self.drop_from_queue(hub, sid);
        self.leave_lobby(hub, sid, LeftReason::Left);
    }

    pub(crate) fn tick_features(&self, hub: &mut Hub, now: Instant) {
        hub.ended_matches.retain(|_, at| now.saturating_duration_since(*at) < ENDED_MATCH_MEMORY);
        self.tick_queues(hub, now);
        self.tick_matches(hub, now);
        self.tick_results(hub, now);
        if let Some(relay) = &self.relay {
            relay.table.lock().unwrap_or_else(|p| p.into_inner()).expire(now);
        }
    }

    /// A spectator arrived: it receives a running match's `match.prepare` (§9.3).
    pub(crate) fn spectator_joined(&self, hub: &mut Hub, sid: SessionId, lobby: &str) {
        self.resend_match(hub, sid, lobby);
    }

    /// The match began play: server bots join the relay.
    pub(crate) fn match_started(&self, hub: &mut Hub, match_id: &str) {
        self.start_bots(hub, match_id);
    }

    /// A match left the table: its relay tokens stop working. Report tokens stay until they expire.
    pub(crate) fn match_removed(&self, hub: &mut Hub, m: &crate::matches::Match) {
        hub.ended_matches.insert(m.id.clone(), Instant::now());
        self.stop_relay(&m.id);
    }
}
