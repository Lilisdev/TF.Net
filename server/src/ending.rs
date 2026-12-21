//! End of match (§10): result comparison, `match.end`, ratings; and the relay, TURN, leaderboard and
//! profile messages (§8.2, §8.3, §11).

use crate::canonical::canonical;
use crate::hub::{Hub, Req, Shared};
use crate::ids;
use crate::lobby::Seat;
use crate::matches::present;
use crate::proto::{bad, fail, Code, Fail, Fields};
use hmac::{Hmac, Mac};
use serde_json::{json, Value};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

/// Report tokens stay valid this long after `match.go`.
pub const REPORT_TOKEN_LIFETIME: Duration = Duration::from_secs(6 * 3600);
pub const TURN_TTL_S: u64 = 600;

impl Shared {
    pub(crate) fn match_result(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?.to_string();
        let tick = f.uint("tick", u32::MAX as u64)?;
        let outcome = f.get("outcome").cloned().ok_or_else(|| bad("outcome is required"))?;
        let state_hash = f.str("state_hash", 64)?.to_string();
        ids::b64_decode(&state_hash).ok_or_else(|| bad("state_hash is base64url"))?;
        let scores = match f.get("scores") {
            Some(Value::Array(items)) if items.len() <= 64 => items,
            _ => return Err(bad("scores is a list")),
        };
        let mut seen = Vec::new();
        for s in scores {
            let sf = Fields(s.as_object().ok_or_else(|| bad("each score is an object"))?);
            let seat = sf.uint("seat", 63)?;
            if !matches!(s.get("score"), Some(v) if v.is_i64() || v.is_u64()) || seen.contains(&seat) {
                return Err(bad("each score is {seat, score} with an integer score, once per seat"));
            }
            seen.push(seat);
        }
        let comparable = json!({ "tick": tick, "outcome": outcome, "scores": scores, "state_hash": state_hash });
        canonical(&comparable).map_err(|_| bad("result cannot be canonicalised (RFC 8785)"))?;
        let m = hub.matches.get_mut(&match_id).ok_or(Fail { code: Code::NotFound, message: "no such match" })?;
        let Some(peer) = m.peers.iter_mut().find(|p| p.device == Some(req.sid)) else {
            return fail(Code::NotAllowed, "not a peer of this match");
        };
        if !m.playing || peer.result.is_some() {
            return fail(Code::WrongState, "no result expected from this device now");
        }
        if peer.lost {
            return fail(Code::WrongState, "this peer was declared lost");
        }
        peer.result = Some(comparable);
        if m.first_result_at.is_none() {
            m.first_result_at = Some(Instant::now());
        }
        self.try_finish(hub, &match_id, false);
        Ok(())
    }

    pub(crate) fn match_desync(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?;
        f.uint("tick", u32::MAX as u64)?;
        let m = hub.matches.get_mut(match_id).ok_or(Fail { code: Code::NotFound, message: "no such match" })?;
        if m.peer_of(req.sid).is_none() {
            return fail(Code::NotAllowed, "not a peer of this match");
        }
        m.desync = true;
        tracing::debug!("match desync reported");
        Ok(())
    }

    /// Ends the match when every remaining device sent its result, or when `force` (results timeout).
    pub(crate) fn try_finish(&self, hub: &mut Hub, match_id: &str, force: bool) {
        let Some(m) = hub.matches.get(match_id) else { return };
        let waiting = m.human_peers().any(|p| !p.lost && p.result.is_none());
        if waiting && !force {
            return;
        }
        let m = hub.matches.remove(match_id).expect("checked");
        let results: Vec<&Value> = m.human_peers().filter_map(|p| p.result.as_ref()).collect();
        let agreed = results.first().filter(|first| results.iter().all(|r| r == *first)).copied();
        let mut end = json!({ "type": "match.end", "match": match_id, "rated": false });
        match agreed {
            Some(result) => {
                end["outcome"] = result["outcome"].clone();
                end["scores"] = result["scores"].clone();
                let ranked = self.features.ranked && m.queue.as_deref() == Some("ranked");
                // Rated needs two agreeing human devices, none missing, and no reported desync.
                let everyone = m.human_peers().all(|p| p.result.is_some());
                if ranked && results.len() >= 2 && everyone && !m.desync {
                    end["rated"] = json!(self.rate(hub, &m, &result["scores"]));
                }
            }
            None => end["disputed"] = json!(true),
        }
        tracing::debug!(rated = end["rated"].as_bool(), disputed = agreed.is_none(), "match ended");
        self.match_removed(hub, &m);
        if let Some(lobby) = hub.lobbies.get(&m.lobby) {
            for sid in lobby.audience() {
                if present(hub, sid, &m.lobby) {
                    hub.send(sid, end.clone());
                }
            }
        }
        self.reopen_lobby(hub, &m.lobby);
    }

    /// Rates the identified human seats by their agreed scores. Bot seats and guests never count.
    fn rate(&self, hub: &mut Hub, m: &crate::matches::Match, scores: &Value) -> bool {
        let score_of = |seat: usize| {
            scores.as_array()?.iter().find(|s| s["seat"].as_u64() == Some(seat as u64))?["score"].as_i64()
        };
        let mut players: Vec<(String, String, i64)> = Vec::new();
        for (i, seat) in m.seats.iter().enumerate() {
            if let Seat::Human { player_id: Some(pid), name, .. } = seat {
                if let Some(score) = score_of(i) {
                    if !players.iter().any(|(p, _, _)| p == pid) {
                        players.push((pid.clone(), name.clone(), score));
                    }
                }
            }
        }
        if players.len() < 2 {
            return false;
        }
        let queue = m.queue.clone().unwrap_or_default();
        hub.ratings.rate_match(&queue, &players);
        if let Err(e) = hub.ratings.save() {
            tracing::warn!(error = %e, "could not save ratings");
        }
        true
    }

    pub(crate) fn tick_results(&self, hub: &mut Hub, now: Instant) {
        let due: Vec<String> = hub
            .matches
            .values()
            .filter(|m| m.first_result_at.is_some_and(|t| now.duration_since(t) >= self.cfg.timers.results))
            .map(|m| m.id.clone())
            .collect();
        for id in due {
            self.try_finish(hub, &id, true);
        }
        hub.report_tokens.retain(|_, (_, expires)| *expires > now);
    }

    pub(crate) fn relay_open(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?.to_string();
        let role = f.opt_str("role", 9)?.unwrap_or("peer");
        if role == "spectator" {
            // The confirmed-input stream for spectators (§9.3) is not implemented; see docs/NOTES-rs.md.
            return fail(Code::FeatureOff, "the spectator input stream is not offered here");
        }
        if role != "peer" {
            return Err(bad("role is peer or spectator"));
        }
        let relay = self.relay.as_ref().ok_or(Fail { code: Code::FeatureOff, message: "relay is off" })?;
        let m = hub.matches.get(&match_id).ok_or(Fail { code: Code::NotFound, message: "no such match" })?;
        let peer = m.peer_of(req.sid).filter(|p| !p.lost).ok_or(Fail { code: Code::NotAllowed, message: "not a peer of this match" })?;
        let token = relay.table.lock().unwrap_or_else(|p| p.into_inner()).issue(&match_id, Some(peer.peer), Instant::now());
        hub.reply(
            req,
            json!({ "type": "relay.ticket", "match": match_id, "udp": relay.public, "token": ids::b64(&token),
                    "expires_s": crate::relay::TICKET_LIFETIME.as_secs() }),
        );
        Ok(())
    }

    pub(crate) fn turn_request(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?;
        let secret = self.cfg.turn_secret.as_ref().ok_or(Fail { code: Code::FeatureOff, message: "turn is off" })?;
        let m = hub.matches.get(match_id).ok_or(Fail { code: Code::NotFound, message: "no such match" })?;
        if m.peer_of(req.sid).is_none() {
            return fail(Code::NotAllowed, "not a peer of this match");
        }
        let now = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
        let username = format!("{}:{}", now + TURN_TTL_S, match_id);
        let mut mac = Hmac::<sha1::Sha1>::new_from_slice(secret.as_bytes()).expect("HMAC takes any key length");
        mac.update(username.as_bytes());
        let credential = ids::b64_std(&mac.finalize().into_bytes());
        hub.reply(
            req,
            json!({ "type": "turn.credentials", "urls": self.cfg.turn_urls, "username": username,
                    "credential": credential, "ttl_s": TURN_TTL_S }),
        );
        Ok(())
    }

    pub(crate) fn leaderboard_get(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let queue = f.str("queue", 32)?.to_string();
        let offset = f.opt_uint("offset", u32::MAX as u64)?.unwrap_or(0) as usize;
        let count = f.opt_uint("count", 100)?.unwrap_or(100) as usize;
        if count == 0 {
            return Err(bad("count is 1 to 100"));
        }
        let now = Instant::now();
        let s = hub.sessions.get_mut(&req.sid).ok_or_else(|| bad("no session"))?;
        if !s.leaderboard_window.hit(now, crate::lobbies::LIST_PERIOD, 1, 1) {
            return fail(Code::RateLimited, "leaderboard.get: 1 per 2 s");
        }
        if !self.features.queues.contains(&queue) {
            return fail(Code::NotFound, "this server has no such queue");
        }
        let rows: Vec<Value> = hub
            .ratings
            .ranking(&queue)
            .into_iter()
            .enumerate()
            .skip(offset)
            .take(count)
            .map(|(i, (id, p, r))| {
                json!({ "rank": i + 1, "player_id": id, "name": p.name, "rating": round1(r.rating),
                        "deviation": round1(r.deviation), "matches": r.matches })
            })
            .collect();
        hub.reply(req, json!({ "type": "leaderboard", "queue": queue, "rows": rows }));
        Ok(())
    }

    pub(crate) fn profile_get(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let player_id = f.str("player_id", 32)?;
        if !ids::is_hex128(player_id) {
            return Err(bad("player_id is 32 lowercase hex digits"));
        }
        let record = hub.ratings.file.players.get(player_id).ok_or(Fail { code: Code::NotFound, message: "no such player" })?;
        let ratings: serde_json::Map<String, Value> = record
            .ratings
            .iter()
            .map(|(q, r)| (q.clone(), json!({ "rating": round1(r.rating), "deviation": round1(r.deviation), "matches": r.matches })))
            .collect();
        let profile = json!({ "type": "profile", "player_id": player_id, "name": record.name, "ratings": ratings });
        hub.reply(req, profile);
        Ok(())
    }

    /// The match began play: the server's bots join the relay.
    pub(crate) fn start_bots(&self, hub: &mut Hub, match_id: &str) {
        let (Some(relay), Some(m)) = (self.relay.as_ref(), hub.matches.get(match_id)) else { return };
        let Some(bot) = m.peers.iter().find(|p| p.device.is_none()) else { return };
        let input_bytes = self.cfg.input["input_bytes"].as_u64().unwrap_or(1) as usize;
        relay.table.lock().unwrap_or_else(|p| p.into_inner()).add_bot(match_id, bot.peer, bot.seats.len(), input_bytes);
    }

    pub(crate) fn stop_relay(&self, match_id: &str) {
        if let Some(relay) = &self.relay {
            relay.table.lock().unwrap_or_else(|p| p.into_inner()).remove_match(match_id);
        }
    }

    /// Takes a report token if it is valid (single use): returns its match.
    pub fn take_report_token(&self, token: &str) -> Option<String> {
        let mut hub = self.lock();
        let (match_id, expires) = hub.report_tokens.remove(token)?;
        (expires > Instant::now()).then_some(match_id)
    }
}

fn round1(x: f64) -> f64 {
    (x * 10.0).round() / 10.0
}
