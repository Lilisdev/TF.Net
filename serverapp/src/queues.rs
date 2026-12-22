//! Queues (§6): FIFO matching of devices with the same TF.Net version, game and `rules_hash`.

use crate::hub::{GameTriple, Hub, Req, SessionId, Shared};
use crate::lobbies::{rules_hash, LocalPlayer};
use crate::proto::{fail, Code, Fail, Fields};
use serde_json::{json, Value};
use std::time::Instant;

#[derive(Clone, Debug)]
pub struct QueueEntry {
    pub sid: SessionId,
    pub queue: String,
    pub tfnet: u32,
    pub game: GameTriple,
    pub rules_hash: String,
    pub rules: Value,
    pub players: Vec<LocalPlayer>,
    pub since: Instant,
    /// When the last `queue.status` went out; another follows every `timers.queue_status`.
    pub status_at: Instant,
}

impl Shared {
    pub(crate) fn queue_join(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let queue = f.str("queue", 32)?.to_string();
        let rules = f.get("rules").cloned().ok_or_else(|| Fail::new(Code::BadRules, "rules is required"))?;
        let hash = rules_hash(&rules)?;
        let players = self.parse_players(hub, req.sid, f)?;
        let session = hub.session(req.sid)?;
        let Some(spec) = self.features.queue(&queue).filter(|q| q.game == session.game.id) else {
            return fail(Code::NotFound, "this server has no such queue for this game");
        };
        if players.len() > spec.players {
            return fail(Code::LobbyFull, "more players than a queue match seats");
        }
        if spec.rated && players.iter().any(|p| p.player_id.is_none()) {
            return fail(Code::NotAllowed, "every player of a rated queue is the identified one of its device");
        }
        let (tfnet, game) = (session.tfnet, session.game.clone());
        hub.sessions.get_mut(&req.sid).expect("checked").queued = true;
        let now = Instant::now();
        hub.queue.push(QueueEntry {
            sid: req.sid,
            queue: queue.clone(),
            tfnet,
            game,
            rules_hash: hash,
            rules,
            players,
            since: now,
            status_at: now,
        });
        hub.reply(req, json!({ "type": "queue.status", "queue": queue, "waiting_s": 0 }));
        self.match_queues(hub);
        Ok(())
    }

    pub(crate) fn queue_leave(&self, hub: &mut Hub, req: Req) -> Result<(), Fail> {
        self.drop_from_queue(hub, req.sid);
        hub.ok(req);
        Ok(())
    }

    pub(crate) fn drop_from_queue(&self, hub: &mut Hub, sid: SessionId) {
        hub.queue.retain(|e| e.sid != sid);
        if let Some(s) = hub.sessions.get_mut(&sid) {
            s.queued = false;
        }
    }

    /// Sends `queue.status` again to every entry that waited `timers.queue_status` since its last one.
    pub(crate) fn tick_queues(&self, hub: &mut Hub, now: Instant) {
        let every = self.cfg.timers.queue_status;
        let mut due = Vec::new();
        for e in hub.queue.iter_mut() {
            if now.saturating_duration_since(e.status_at) >= every {
                e.status_at = now;
                let waiting = now.saturating_duration_since(e.since).as_secs();
                due.push((e.sid, json!({ "type": "queue.status", "queue": e.queue, "waiting_s": waiting })));
            }
        }
        for (sid, status) in due {
            hub.send(sid, status);
        }
    }

    /// The grouping order is this server's choice (NOTES.md, "Queues").
    /// Takes waiting entries in arrival order; the first group with the same queue, version, game and
    /// rules that fills the queue's `players` seats exactly becomes a lobby and goes straight to §7.
    pub(crate) fn match_queues(&self, hub: &mut Hub) {
        loop {
            let Some(group) = find_group(&hub.queue, |q| self.features.queue(q).map_or(0, |s| s.players)) else {
                return;
            };
            let entries: Vec<QueueEntry> = group.iter().map(|i| hub.queue[*i].clone()).collect();
            let mut index = 0;
            hub.queue.retain(|_| {
                let keep = !group.contains(&index);
                index += 1;
                keep
            });
            let first = &entries[0];
            let spec = self.features.queue(&first.queue).expect("entries name a configured queue").clone();
            let seated: Vec<(SessionId, Vec<LocalPlayer>)> =
                entries.iter().map(|e| (e.sid, e.players.clone())).collect();
            let lobby = self.queue_lobby(
                hub,
                &spec,
                first.game.clone(),
                &seated,
                first.rules.clone(),
                first.rules_hash.clone(),
            );
            tracing::debug!(queue = %first.queue, devices = entries.len(), "queue matched");
            self.broadcast_lobby(hub, &lobby, None);
            self.prepare_match(hub, &lobby, None);
        }
    }
}

fn find_group(queue: &[QueueEntry], seats_of: impl Fn(&str) -> usize) -> Option<Vec<usize>> {
    for (i, head) in queue.iter().enumerate() {
        let seats = seats_of(&head.queue);
        let mut group = vec![i];
        let mut count = head.players.len();
        for (j, e) in queue.iter().enumerate().skip(i + 1) {
            if count == seats {
                break;
            }
            let same = e.queue == head.queue
                && e.tfnet == head.tfnet
                && e.game == head.game
                && e.rules_hash == head.rules_hash;
            if same && count + e.players.len() <= seats {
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
