//! Routes every message after `hello`/`identify` to its feature, and the session lifecycle hooks.

use crate::hub::{Hub, Req, SessionId, Shared};
use crate::proto::{fail, Code, Fail, Fields};
use std::time::Instant;

/// The feature each message type belongs to, for `feature_off` (§3).
fn feature_of(kind: &str) -> Option<&'static str> {
    Some(match kind {
        "lobby.create" | "lobby.list" | "lobby.join" | "lobby.leave" | "lobby.update" | "seat.update" | "seat.kick"
        | "seat.bot" | "match.start" => "lobbies",
        "lobby.spectate" => "spectators",
        "queue.join" | "queue.leave" => "queues",
        "relay.open" => "relay",
        "turn.request" => "turn",
        "leaderboard.get" | "profile.get" => "leaderboard",
        _ => return None,
    })
}

impl Shared {
    fn feature_on(&self, name: &str) -> bool {
        let f = &self.features;
        match name {
            "lobbies" => f.lobbies,
            "spectators" => f.spectators > 0,
            "queues" => !f.queues.is_empty(),
            "relay" => f.relay,
            "turn" => f.turn,
            "leaderboard" => f.leaderboard,
            _ => true,
        }
    }

    pub(crate) fn dispatch_feature(&self, hub: &mut Hub, req: Req, kind: &str, f: &Fields) -> Result<(), Fail> {
        if let Some(feature) = feature_of(kind) {
            if !self.feature_on(feature) {
                return fail(Code::FeatureOff, "this feature is off on this server");
            }
        }
        match kind {
            "lobby.create" => self.lobby_create(hub, req, f),
            "lobby.list" => self.lobby_list(hub, req, f),
            "lobby.join" => self.lobby_join(hub, req, f),
            "lobby.spectate" => self.lobby_spectate(hub, req, f),
            "lobby.leave" => self.lobby_leave(hub, req),
            "lobby.update" => self.lobby_update(hub, req, f),
            "seat.update" => self.seat_update(hub, req, f),
            "seat.bot" => self.seat_bot(hub, req, f),
            "seat.kick" => self.seat_kick(hub, req, f),
            "match.start" => self.match_start(hub, req, f),
            "match.ready" => self.match_ready(hub, req, f),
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
        if let Some(state) = hub.lobbies.get(&id).map(crate::lobby::Lobby::state_json) {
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
        self.leave_lobby(hub, sid);
    }

    pub(crate) fn tick_features(&self, hub: &mut Hub, now: Instant) {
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
    pub(crate) fn match_removed(&self, _hub: &mut Hub, m: &crate::matches::Match) {
        self.stop_relay(&m.id);
    }

    /// A device peer of a playing match is gone; when no device peer remains, the match ends unrated.
    pub(crate) fn peer_gone(&self, hub: &mut Hub, match_id: &str) {
        let Some(m) = hub.matches.get(match_id) else { return };
        if m.human_peers().all(|p| p.lost) {
            let m = hub.matches.remove(match_id).expect("checked");
            self.match_removed(hub, &m);
            self.reopen_lobby(hub, &m.lobby);
        }
    }
}
