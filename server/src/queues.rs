//! Queues (§6): FIFO matching of devices with the same game and `rules_hash`.

use crate::hub::{GameTriple, Hub, Req, SessionId, Shared};
use crate::lobbies::{rules_hash, LocalPlayer};
use crate::proto::{bad, fail, Code, Fail, Fields};
use serde_json::{json, Value};
use std::time::Instant;

#[derive(Clone, Debug)]
pub struct QueueEntry {
    pub sid: SessionId,
    pub queue: String,
    pub game: GameTriple,
    pub rules_hash: String,
    /// The rules, when the device sent them along (see docs/NOTES-rs.md); otherwise null.
    pub rules: Value,
    pub players: Vec<LocalPlayer>,
    pub since: Instant,
}

impl Shared {
    pub(crate) fn queue_join(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let queue = f.str("queue", 32)?.to_string();
        let hash = f.str("rules_hash", 64)?.to_string();
        if crate::ids::b64_decode(&hash).is_none_or(|b| b.len() != 32) {
            return Err(bad("rules_hash is 32 bytes in base64url"));
        }
        let rules = match f.get("rules") {
            None => Value::Null,
            Some(r) => {
                if rules_hash(r)? != hash {
                    return Err(bad("rules do not hash to rules_hash"));
                }
                r.clone()
            }
        };
        let players = self.parse_players(hub, req.sid, f)?;
        if !self.features.queues.contains(&queue) {
            return fail(Code::NotFound, "this server has no such queue");
        }
        if players.len() > self.cfg.queue_players {
            return fail(Code::LobbyFull, "more players than a queue match seats");
        }
        if queue == "ranked" && players.iter().any(|p| p.player_id.is_none()) {
            return fail(Code::NotAllowed, "every player of a ranked queue must be identified");
        }
        let session = hub.session(req.sid)?;
        if session.lobby.is_some() || session.queued {
            return fail(Code::WrongState, "already in a lobby or queue");
        }
        let game = session.game.clone();
        hub.sessions.get_mut(&req.sid).expect("checked").queued = true;
        hub.queue.push(QueueEntry { sid: req.sid, queue: queue.clone(), game, rules_hash: hash, rules, players, since: Instant::now() });
        hub.reply(req, json!({ "type": "queue.status", "queue": queue, "waiting_s": 0 }));
        self.match_queues(hub);
        Ok(())
    }

    pub(crate) fn queue_leave(&self, hub: &mut Hub, req: Req) -> Result<(), Fail> {
        if !hub.session(req.sid)?.queued {
            return fail(Code::WrongState, "not in a queue");
        }
        self.drop_from_queue(hub, req.sid);
        Ok(())
    }

    pub(crate) fn drop_from_queue(&self, hub: &mut Hub, sid: SessionId) {
        hub.queue.retain(|e| e.sid != sid);
        if let Some(s) = hub.sessions.get_mut(&sid) {
            s.queued = false;
        }
    }

    /// Takes waiting entries in arrival order; the first group with the same queue, game and rules
    /// that fills `queue_players` seats exactly becomes a lobby and goes straight to match start.
    pub(crate) fn match_queues(&self, hub: &mut Hub) {
        loop {
            let Some(group) = find_group(&hub.queue, self.cfg.queue_players) else { return };
            let entries: Vec<QueueEntry> = group.iter().map(|i| hub.queue[*i].clone()).collect();
            let mut index = 0;
            hub.queue.retain(|_| {
                let keep = !group.contains(&index);
                index += 1;
                keep
            });
            let first = &entries[0];
            let rules = entries.iter().map(|e| e.rules.clone()).find(|r| !r.is_null()).unwrap_or(Value::Null);
            let seated: Vec<(SessionId, Vec<LocalPlayer>)> = entries.iter().map(|e| (e.sid, e.players.clone())).collect();
            let lobby = self.queue_lobby(hub, &first.queue, first.game.clone(), &seated, rules, first.rules_hash.clone());
            tracing::debug!(queue = %first.queue, devices = entries.len(), "queue matched");
            self.broadcast_lobby(hub, &lobby, None);
            self.prepare_match(hub, &lobby, None);
        }
    }
}

fn find_group(queue: &[QueueEntry], seats: usize) -> Option<Vec<usize>> {
    for (i, head) in queue.iter().enumerate() {
        let mut group = vec![i];
        let mut count = head.players.len();
        for (j, e) in queue.iter().enumerate().skip(i + 1) {
            if count == seats {
                break;
            }
            if e.queue == head.queue && e.game == head.game && e.rules_hash == head.rules_hash && count + e.players.len() <= seats {
                group.push(j);
                count += e.players.len();
            }
        }
        if count == seats {
            return Some(group);
        }
    }
    None
}
